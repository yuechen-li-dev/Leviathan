using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Leviathan.Server.Platform.Identity;
using Microsoft.AspNetCore.Http.Features;

namespace Leviathan.Server.Desktop;

/// <summary>Only the local launcher can run the bundled translator. Never accept a client path or command.</summary>
internal sealed class DesktopExchange : IDisposable
{
    private const long Limit = 64L * 1024 * 1024;
    private static readonly string Module = Path.Combine(AppContext.BaseDirectory, "modules", "exchange");
    private static readonly string Worker = Path.Combine(Module, OperatingSystem.IsWindows() ? "Aetheris.Connectors.exe" : "Aetheris.Connectors");
    private static readonly string Script = Path.Combine(Module, "AetherisExchange");
    private sealed record Job(DirectoryInfo Root, string Provider, string[] Hashes, string RequestHash, DateTime Expires)
    {
        public string Folder => Path.Combine(Root.FullName, "job");
    }
    private readonly Dictionary<Guid, Job> pending = [];
    private readonly SemaphoreSlim gate = new(1, 1);
    public string[] Providers => new[] { "fusion", "solidworks" }.Where(provider =>
        File.Exists(Worker) && File.Exists(Path.Combine(Module, provider + ".enabled")) &&
        (provider == "fusion" ? File.Exists(Path.Combine(Script, "AetherisExchange.py")) : OperatingSystem.IsWindows())).ToArray();

    public void Map(WebApplication app)
    {
        var routes = app.MapGroup("/__helios/exchange").RequireAuthorization().AddEndpointFilter<LeviathanCsrfFilter>();
        routes.MapPost("/start", Task<IResult> (HttpContext http) => Guard(http, () => Start(http)));
        routes.MapPost("/{id:guid}/{action}", (Guid id, string action, HttpContext http) =>
            Guard(http, () => Finish(id, action, http.RequestAborted)));
    }

    private async Task<IResult> Guard(HttpContext http, Func<Task<IResult>> work)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await gate.WaitAsync(0)) return Results.Conflict(new { message = "Another CAD translation is running. Retry after it finishes." });
        try
        {
            foreach (var (id, job) in pending.Where(pair => pair.Value.Expires < DateTime.UtcNow).ToArray())
            {
                pending.Remove(id);
                Discard(job.Root);
            }
            return await work();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or TimeoutException or System.ComponentModel.Win32Exception or BadHttpRequestException)
        {
            return Results.BadRequest(new { message = e.Message });
        }
        finally { gate.Release(); }
    }

    private async Task<IResult> Start(HttpContext http)
    {
        var ct = http.RequestAborted;
        if (http.Request.ContentLength is not (> 0 and <= Limit + 131072) || !http.Request.HasFormContentType)
            throw new InvalidDataException("Select up to 64 files totaling 64 MiB per translator.");
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = Limit + 131072;
        var files = (await http.Request.ReadFormAsync(ct)).Files;
        if (files.Count is < 1 or > 64 || files.Any(f => f.Length == 0) || files.Sum(f => f.Length) > Limit)
            throw new InvalidDataException("Select 1–64 nonempty files totaling at most 64 MiB.");
        var extensions = files.Select(f => Path.GetExtension(f.FileName).ToLowerInvariant()).ToArray();
        var provider = extensions.All(e => e is ".sat" or ".smt") ? "fusion" :
            extensions.All(e => e is ".x_t" or ".x_b") ? "solidworks" :
            throw new InvalidDataException("Send SAT/SMT or X_T/X_B in separate groups.");
        if (!Providers.Contains(provider)) throw new InvalidDataException($"Install the {provider} Desktop module or supply STEP.");
        if (provider == "fusion" && pending.Count >= 4)
            throw new InvalidDataException("Finish or cancel the pending Fusion requests first.");
        var root = Directory.CreateTempSubdirectory("helios-cad-");
        var retained = false;
        try
        {
            var folder = Path.Combine(root.FullName, "job");
            var inputs = extensions.Select((ext, i) => Path.Combine(root.FullName, i + ext)).ToArray();
            for (var i = 0; i < files.Count; i++)
            {
                await using var output = new FileStream(inputs[i], FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await files[i].CopyToAsync(output, ct);
            }
            var hashes = inputs.Select(Digest).ToArray();
            await Run(ct, "prepare", folder, inputs);
            foreach (var input in inputs) File.Delete(input);
            var request = Path.Combine(folder, "request.json");
            var job = new Job(root, provider, hashes, Digest(request), DateTime.UtcNow.AddMinutes(30));
            if (provider == "solidworks") return await Qualify(job, ct);
            var id = Guid.NewGuid();
            pending.Add(id, job);
            retained = true;
            return Results.Ok(new { id, request, script = Script, job.Expires });
        }
        finally { if (!retained) Discard(root); }
    }

    private async Task<IResult> Finish(Guid id, string action, CancellationToken ct)
    {
        if (action is not ("check" or "cancel") || !pending.TryGetValue(id, out var job))
            return Results.NotFound(new { message = "This exchange expired. Import the original files again." });
        if (action == "check")
        {
            // Fusion writes the receipt in place. Do not consume a job while the writer is still open.
            try
            {
                using var receipt = File.Open(Path.Combine(job.Folder, "fusion.json"), FileMode.Open, FileAccess.Read, FileShare.None);
                if (receipt.Length == 0) return Results.Ok(new { waiting = true });
            }
            catch (IOException) { return Results.Ok(new { waiting = true }); }
        }
        pending.Remove(id);
        try { return action == "cancel" ? Results.NoContent() : await Qualify(job, ct); }
        finally { Discard(job.Root); }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static async Task<IResult> Qualify(Job job, CancellationToken ct)
    {
        if (Digest(Path.Combine(job.Folder, "request.json")) != job.RequestHash ||
            Directory.EnumerateDirectories(job.Folder, "check-*").Any())
            throw new InvalidDataException("Exchange job changed. Reimport the source files.");
        var error = await Run(ct, job.Provider == "solidworks" ? "solidworks" : "qualify", job.Folder);
        var reports = Directory.GetDirectories(job.Folder, "check-*");
        if (reports.Length != 1 || !File.Exists(Path.Combine(reports[0], "report.json")))
            throw new InvalidDataException(error ?? "Missing qualification report. Check the CAD session and FreeCAD installation.");
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(reports[0], "report.json"), ct));
        var report = document.RootElement;
        var items = report.GetProperty("items");
        if (report.GetProperty("schema").GetString() != "aetheris.qualification/1" ||
            report.GetProperty("requestSha256").GetString() != job.RequestHash ||
            report.GetProperty("provider").GetString() != job.Provider || items.GetArrayLength() != job.Hashes.Length)
            throw new InvalidDataException("Mismatched exchange report.");
        var results = new List<object>();
        long remaining = Limit;
        for (int i = 0; i < items.GetArrayLength(); i++)
        {
            var item = items[i];
            if (item.GetProperty("index").GetInt32() != i || item.GetProperty("asset").GetProperty("sha256").GetString() != job.Hashes[i])
                throw new InvalidDataException("Unexpected exchange input or result order.");
            if (!item.GetProperty("passed").GetBoolean())
            {
                results.Add(new { error = item.GetProperty("error").GetString()?.Trim().Split('\n').Last() });
                continue;
            }
            var path = Path.Combine(reports[0], $"{i}.ap242.step");
            if (new FileInfo(path).Length > remaining)
            {
                results.Add(new { error = "Translated batch exceeds 64 MiB. Retry this part separately." });
                continue;
            }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != item.GetProperty("evidence").GetProperty("sha256").GetString())
                throw new InvalidDataException("AP242 output changed after qualification.");
            remaining -= bytes.Length;
            results.Add(new { sourceSha256 = job.Hashes[i], step = Encoding.UTF8.GetString(bytes) });
        }
        return Results.Ok(new { provider = job.Provider, version = report.GetProperty("hostVersion").GetString(), items = results });
    }

    private static async Task<string?> Run(CancellationToken ct, string command, string folder, params string[] inputs)
    {
        var start = new ProcessStartInfo(Worker) { WorkingDirectory = Module, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(command);
        start.ArgumentList.Add(folder);
        foreach (var input in inputs) start.ArgumentList.Add(input);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the Desktop exchange module.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // Allow the worker to restore the active document even if the browser tab goes away.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(command == "solidworks" ? CancellationToken.None : ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Translation timed out. Check the CAD session and retry a smaller batch.");
        }
        await stdout;
        var message = (await stderr).Trim();
        if (process.ExitCode == 0) return null;
        if (message.Length == 0) message = "Translation failed. Check the host application and FreeCAD.";
        if (command == "prepare") throw new InvalidDataException(message);
        return message; // Mixed batches return nonzero even when some reports passed.
    }

    private static void Discard(DirectoryInfo root)
    {
        try { root.Delete(recursive: true); }
        catch (IOException) { /* In use by the external CAD application. */ }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        foreach (var job in pending.Values) Discard(job.Root);
        gate.Dispose();
    }
}
