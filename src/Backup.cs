using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.SystemBackupService;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NextcloudBackup;

internal static class Store
{
    internal static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromMinutes(15), MaxResponseContentBufferSize = 1024 * 1024 };
    internal static readonly SemaphoreSlim Gate = new(1, 1);
    internal static string Vault(IApplicationPaths p) => Path.Combine(p.ProgramDataPath, ".nextcloud-backup");
    internal static string FileName(IApplicationPaths p) => Path.Combine(Vault(p), "access.json");
    internal static Credentials Read(IApplicationPaths p) =>
        JsonSerializer.Deserialize<Credentials>(File.ReadAllText(FileName(p))) ?? throw new InvalidDataException();

    internal static void Save(IApplicationPaths p, Credentials auth)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var dir = Vault(p);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Directory.CreateDirectory(dir, mode | UnixFileMode.UserExecute);
        if (new DirectoryInfo(dir).LinkTarget != null) throw new IOException();
        File.SetUnixFileMode(dir, mode | UnixFileMode.UserExecute);
        var temp = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions
            { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = mode }))
                JsonSerializer.Serialize(stream, auth);
            File.Move(temp, FileName(p), true);
            File.SetUnixFileMode(FileName(p), mode);
        }
        finally { File.Delete(temp); }
    }

    internal static async Task Run(IApplicationPaths p, IBackupService service, bool latest,
        IProgress<double> progress, CancellationToken token)
    {
        if (!await Gate.WaitAsync(0, token)) throw new InvalidOperationException("Sauvegarde déjà en cours.");
        var stage = "Connexion";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromHours(4));
            var ct = timeout.Token;
            var auth = Read(p);
            var client = new Dav(auth, Http);
            await client.Check(ct);
            stage = "Création du ZIP";
            progress.Report(5);
            var manifest = latest
                ? (await service.EnumerateBackups()).OrderByDescending(x => x.DateCreated).First()
                : await service.CreateBackupAsync(new BackupOptionsDto { Database = true });
            var name = Path.GetFileName(manifest.Path);
            if (string.IsNullOrEmpty(name) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var path = Path.Combine(p.BackupPath, name);
            if (new FileInfo(path).LinkTarget != null) throw new IOException();
            using (var zip = ZipFile.OpenRead(path))
            {
                if (!zip.Entries.Any(e => e.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    || zip.Entries.Any(e => e.FullName.Contains(".nextcloud-backup", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException();
            }
            progress.Report(25);
            stage = "Transfert ou comparaison SHA-256";
            await client.Transfer(path, progress, ct);
            if (auth.KeepThree)
            {
                stage = "Conservation des trois derniers ZIP Nextcloud";
                progress.Report(95);
                await client.Prune(name, Vault(p), ct);
            }
            progress.Report(100);
            File.WriteAllText(Path.Combine(Vault(p), "verified"), DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var code = ex is HttpRequestException h && h.StatusCode.HasValue ? " HTTP " + (int)h.StatusCode : "";
            throw new InvalidOperationException(stage + " en échec." + code);
        }
        finally { Gate.Release(); }
    }
}

public sealed class WeeklyBackup(IApplicationPaths paths, IBackupService service, ITaskManager tasks) : IScheduledTask
{
    public string Name => "Sauvegarder Jellyfin vers Nextcloud";
    public string Key => "NextcloudBackupWeekly";
    public string Category => "Sauvegarde Nextcloud";
    public string Description => "Crée un ZIP local et vérifie sa copie sur Nextcloud.";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger,
            DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks };
    }
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddHours(3);
        while (tasks.ScheduledTasks.Any(t => t.ScheduledTask.Key == "RefreshLibrary" && t.State != TaskState.Idle))
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("Analyse en cours depuis plus de trois heures.");
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        }
        await Store.Run(paths, service, false, progress, cancellationToken);
    }
}

[ApiController, Authorize(Policy = "RequiresElevation"), Route("NextcloudBackup")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CloudController(IApplicationPaths paths, IBackupService service) : ControllerBase
{
    private sealed record Flow(Target Target, string Token, DateTime Until, string Owner);
    private static Flow? pending;
    private string Owner => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? "";

    [HttpGet]
    public IActionResult Status()
    {
        var stamp = Path.Combine(Store.Vault(paths), "verified");
        var connected = System.IO.File.Exists(Store.FileName(paths));
        return Ok(new { Connected = connected, KeepThree = connected && Store.Read(paths).KeepThree,
            Verified = System.IO.File.Exists(stamp) ? System.IO.File.ReadAllText(stamp) : "" });
    }

    [HttpPost("Retention")]
    public async Task<IActionResult> Retention([FromBody] bool keepThree)
    {
        if (!await Store.Gate.WaitAsync(0)) return Conflict();
        try
        {
            var auth = Store.Read(paths);
            if (keepThree)
            {
                var client = new Dav(auth, Store.Http);
                await client.Check(HttpContext.RequestAborted);
                await client.Inventory(HttpContext.RequestAborted);
            }
            Store.Save(paths, auth with { KeepThree = keepThree });
            return Ok(new { KeepThree = keepThree });
        }
        catch { return BadRequest(); }
        finally { Store.Gate.Release(); }
    }

    [HttpPost("Connect")]
    public async Task<IActionResult> Connect([FromBody] Target target)
    {
        try
        {
            var origin = target.Origin();
            using var req = new HttpRequestMessage(HttpMethod.Post, origin + "/index.php/login/v2");
            req.Headers.UserAgent.ParseAdd("Jellyfin-Nextcloud-Backup/1.0");
            using var res = await Store.Http.SendAsync(req);
            res.EnsureSuccessStatusCode();
            var data = await res.Content.ReadFromJsonAsync<JsonElement>();
            var login = new Uri(data.GetProperty("login").GetString()!);
            if (login.GetLeftPart(UriPartial.Authority) != origin || login.UserInfo != "") return BadRequest();
            pending = new(target, data.GetProperty("poll").GetProperty("token").GetString()!,
                DateTime.UtcNow.AddMinutes(15), Owner);
            return Ok(new { Login = login.AbsoluteUri });
        }
        catch { return BadRequest(); }
    }

    [HttpPost("Poll")]
    public async Task<IActionResult> Poll()
    {
        if (!await Store.Gate.WaitAsync(0)) return Conflict();
        try
        {
            var flow = pending;
            if (flow == null || flow.Until < DateTime.UtcNow || flow.Owner != Owner) return BadRequest();
            using var res = await Store.Http.PostAsync(flow.Target.Origin() + "/index.php/login/v2/poll",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = flow.Token }));
            if (res.StatusCode == HttpStatusCode.NotFound) return Ok(new { Waiting = true });
            res.EnsureSuccessStatusCode();
            var data = await res.Content.ReadFromJsonAsync<JsonElement>();
            if (data.GetProperty("loginName").GetString() != flow.Target.Account) return BadRequest();
            var auth = new Credentials(flow.Target, data.GetProperty("appPassword").GetString()!);
            await new Dav(auth, Store.Http).Check(HttpContext.RequestAborted);
            Store.Save(paths, auth);
            System.IO.File.Delete(Path.Combine(Store.Vault(paths), "verified"));
            pending = null;
            return Ok(new { Waiting = false });
        }
        catch { return BadRequest(); }
        finally { Store.Gate.Release(); }
    }

    [HttpPost("Latest")]
    public async Task<IActionResult> Latest()
    {
        try
        {
            await Store.Run(paths, service, true, new Progress<double>(), HttpContext.RequestAborted);
            return Ok(new { Verified = true });
        }
        catch (InvalidOperationException ex) { return BadRequest(new { Error = ex.Message }); }
    }

    [HttpPost("Disconnect")]
    public async Task<IActionResult> Disconnect()
    {
        if (!await Store.Gate.WaitAsync(0)) return Conflict();
        try
        {
            pending = null;
            System.IO.File.Delete(Store.FileName(paths));
            System.IO.File.Delete(Path.Combine(Store.Vault(paths), "verified"));
            return Ok(new { Connected = false });
        }
        finally { Store.Gate.Release(); }
    }
}
