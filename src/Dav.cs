using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Jellyfin.Plugin.NextcloudBackup;

public record Target(string Server, string Account, string Folder, long FolderId)
{
    public string Origin()
    {
        if (!Uri.TryCreate(Server, UriKind.Absolute, out var u) || u.Scheme != "https"
            || u.UserInfo != "" || u.PathAndQuery != "/" || u.Fragment != "" || FolderId <= 0
            || string.IsNullOrWhiteSpace(Account) || Account.Contains(':') || Account.Contains('/')
            || string.IsNullOrWhiteSpace(Folder) || Folder.Contains('\\')
            || Folder.Split('/').Append(Account).Any(x => x is "." or ".." || x.Any(char.IsControl)))
            throw new ArgumentException();
        return u.GetLeftPart(UriPartial.Authority);
    }

    internal string DirectoryUrl => Origin() + "/remote.php/dav/files/" + Uri.EscapeDataString(Account) + "/" +
        string.Concat(Folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(x => Uri.EscapeDataString(x) + "/"));
}

internal sealed record Credentials(Target Target, string Password, bool KeepThree = false);
internal sealed partial class Dav(Credentials auth, HttpClient http)
{
    private readonly Target target = auth.Target;
    private async Task<HttpResponseMessage> Send(string method, string uri, CancellationToken ct,
        HttpContent? body = null, string? destination = null, long size = 0, EntityTagHeaderValue? match = null, string depth = "0")
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(target.Account + ":" + auth.Password)));
        if (method == "PROPFIND") req.Headers.Add("Depth", depth);
        if (destination != null)
        {
            req.Headers.Add("Destination", destination);
            req.Headers.Add("OC-Total-Length", size.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (method == "MOVE") req.Headers.Add("Overwrite", "F");
        }
        if (match != null) req.Headers.IfMatch.Add(match);
        req.Content = body;
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public async Task Check(CancellationToken ct)
    {
        const string query = "<d:propfind xmlns:d='DAV:' xmlns:o='http://owncloud.org/ns'><d:prop><o:fileid/><d:resourcetype/></d:prop></d:propfind>";
        using var res = await Send("PROPFIND", target.DirectoryUrl, ct, new StringContent(query, Encoding.UTF8, "application/xml"));
        if (res.StatusCode != HttpStatusCode.MultiStatus) throw new InvalidDataException();
        await res.Content.LoadIntoBufferAsync(1024 * 1024, ct);
        var xml = XDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        XNamespace d = "DAV:", o = "http://owncloud.org/ns";
        var response = xml.Descendants(d + "response").Single();
        if ((long?)response.Descendants(o + "fileid").SingleOrDefault() != target.FolderId ||
            !response.Descendants(d + "collection").Any()) throw new InvalidDataException();
    }

    public async Task Transfer(string path, IProgress<double> progress, CancellationToken ct)
    {
        var dest = target.DirectoryUrl + Uri.EscapeDataString(Path.GetFileName(path));
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, ct);
        file.Position = 0;
        using var head = await Send("HEAD", dest, ct);
        if (head.StatusCode == HttpStatusCode.NotFound)
        {
            var staging = target.Origin() + "/remote.php/dav/uploads/" + Uri.EscapeDataString(target.Account) + "/" + Guid.NewGuid().ToString("N");
            using var start = await Send("MKCOL", staging, ct, destination: dest, size: file.Length);
            start.EnsureSuccessStatusCode();
            byte[] buffer = new byte[10 * 1024 * 1024];
            for (int i = 1; file.Position < file.Length; i++)
            {
                if (i > 10000) throw new InvalidDataException();
                int count = (int)Math.Min(file.Length - file.Position, buffer.Length);
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                using var part = await Send("PUT", staging + "/" + i.ToString("D5"), ct,
                    new ByteArrayContent(buffer, 0, count), dest, file.Length);
                part.EnsureSuccessStatusCode();
                progress.Report(25 + 55.0 * file.Position / file.Length);
            }
            await Check(ct);
            using var move = await Send("MOVE", staging + "/.file", ct, destination: dest, size: file.Length);
            move.EnsureSuccessStatusCode();
        }
        else head.EnsureSuccessStatusCode();

        progress.Report(85);
        using var remote = await Send("GET", dest, ct);
        remote.EnsureSuccessStatusCode();
        await using var stream = await remote.Content.ReadAsStreamAsync(ct);
        var copyHash = await SHA256.HashDataAsync(stream, ct);
        if (!hash.SequenceEqual(copyHash)) throw new InvalidDataException();
        progress.Report(94);
    }
}
