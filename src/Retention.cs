using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml.Linq;

namespace Jellyfin.Plugin.NextcloudBackup;

internal sealed partial class Dav
{
    internal record Archive(string Name, EntityTagHeaderValue Tag);

    private static bool IsBackupName(string name) =>
        name.Length == "jellyfin-backup-20260101000000.zip".Length &&
        DateTime.TryParseExact(name, "'jellyfin-backup-'yyyyMMddHHmmss'.zip'",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal async Task<List<Archive>> Inventory(CancellationToken ct)
    {
        const string query = "<d:propfind xmlns:d='DAV:' xmlns:o='http://owncloud.org/ns'><d:prop><o:fileid/><d:resourcetype/><d:getetag/></d:prop></d:propfind>";
        using var res = await Send("PROPFIND", target.DirectoryUrl, ct,
            new StringContent(query, System.Text.Encoding.UTF8, "application/xml"), depth: "1");
        if (res.StatusCode != HttpStatusCode.MultiStatus) throw new InvalidDataException();
        await res.Content.LoadIntoBufferAsync(8 * 1024 * 1024, ct);
        var xml = XDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        XNamespace d = "DAV:", o = "http://owncloud.org/ns";
        var root = new Uri(target.DirectoryUrl);
        string prefix = Uri.UnescapeDataString(root.AbsolutePath);
        var found = new Dictionary<string, Archive>(StringComparer.Ordinal);
        bool confirmed = false;
        foreach (var response in xml.Descendants(d + "response"))
        {
            var href = (string?)response.Element(d + "href");
            if (string.IsNullOrEmpty(href) || !Uri.TryCreate(root, href, out var u) ||
                u.GetLeftPart(UriPartial.Authority) != target.Origin() || u.Query != "" || u.Fragment != "") continue;
            var path = Uri.UnescapeDataString(u.AbsolutePath);
            var props = response.Elements(d + "propstat")
                .Where(x => ((string?)x.Element(d + "status"))?.Contains(" 200 ", StringComparison.Ordinal) == true)
                .SelectMany(x => x.Elements(d + "prop")).ToList();
            var types = props.Elements(d + "resourcetype").ToList();
            if (path.TrimEnd('/') == prefix.TrimEnd('/'))
            {
                if (types.Elements(d + "collection").Any() &&
                    (long?)props.Elements(o + "fileid").SingleOrDefault() == target.FolderId) confirmed = true;
                continue;
            }
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || types.Count != 1 || types[0].HasElements) continue;
            var name = path[prefix.Length..];
            if (!IsBackupName(name)) continue;
            if (!EntityTagHeaderValue.TryParse((string?)props.Elements(d + "getetag").SingleOrDefault(), out var tag)
                || tag.IsWeak || tag.Tag == "*") throw new InvalidDataException();
            found.Add(name, new Archive(name, tag));
        }
        if (!confirmed) throw new InvalidDataException();
        return found.Values.OrderByDescending(a => a.Name, StringComparer.Ordinal).ToList();
    }

    private async Task<bool> IsJellyfin(Archive entry, string vault, CancellationToken ct)
    {
        using var res = await Send("GET", target.DirectoryUrl + entry.Name, ct, match: entry.Tag);
        if (res.StatusCode != HttpStatusCode.OK || res.Headers.ETag?.Tag != entry.Tag.Tag || res.Headers.ETag.IsWeak)
            throw new InvalidDataException();
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        await using var tmp = new FileStream(Path.Combine(vault, Guid.NewGuid().ToString("N")),
            new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        await res.Content.CopyToAsync(tmp, ct);
        tmp.Position = 0;
        try
        {
            using var zip = new ZipArchive(tmp, ZipArchiveMode.Read, true);
            var manifest = zip.GetEntry("manifest.json");
            if (manifest == null || manifest.Length > 1024 * 1024) return false;
            using var stream = manifest.Open();
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ServerVersion", out _)
                && root.TryGetProperty("BackupEngineVersion", out _) && root.TryGetProperty("Options", out _)
                && root.TryGetProperty("DateCreated", out _);
        }
        catch (InvalidDataException) { return false; }
        catch (JsonException) { return false; }
    }

    public async Task Prune(string current, string vault, CancellationToken ct)
    {
        var list = await Inventory(ct);
        if (!list.Any(a => a.Name == current)) throw new InvalidDataException();
        if (list.Count <= 3) return;
        var valid = new List<Archive>();
        foreach (var entry in list)
            if (await IsJellyfin(entry, vault, ct)) valid.Add(entry);
        if (!valid.Take(3).Any(a => a.Name == current)) throw new InvalidDataException();

        foreach (var old in valid.Skip(3).Reverse())
        {
            var fresh = await Inventory(ct);
            if (!valid.Take(3).Append(old).All(fresh.Contains)) throw new InvalidDataException();
            using var res = await Send("DELETE", target.DirectoryUrl + old.Name, ct, match: old.Tag);
            if (res.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK)) throw new InvalidDataException();
        }
    }
}
