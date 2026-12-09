using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LocalDiskBrowser.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LocalDiskBrowser.Controllers
{
    /// <summary>One allowed deploy target (config <c>Deploy:Targets</c>).</summary>
    public class DeployTarget
    {
        public string? Pool { get; set; }
        public string? Path { get; set; }
    }

    public class DeployForm
    {
        public IFormFile? File { get; set; }
        public string? Pool { get; set; }
        public string? Path { get; set; }
        /// <summary>Paths (relative to Path) to keep; repeat the field or separate with commas.</summary>
        public string[]? Exclude { get; set; }
    }

    /// <summary>
    /// CI/CD deploy: upload an archive, stop the IIS pool, wipe the deploy folder (except the excluded paths),
    /// unpack the archive there, start the pool. Authenticated with an API key (header X-Deploy-Key), not the login cookie.
    /// </summary>
    [ApiController]
    [AllowAnonymous]
    [Route("api/deploy")]
    public class DeployController : ControllerBase
    {
        // One deploy at a time per pool.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object AuditLock = new();

        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;
        private readonly IisPoolService _iis;

        public DeployController(IConfiguration config, IWebHostEnvironment env, IisPoolService iis)
        {
            _config = config; _env = env; _iis = iis;
        }

        [HttpPost]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        [DisableRequestSizeLimit]
        [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
        public async Task<IActionResult> Deploy([FromForm] DeployForm form)
        {
            // ---- authentication: API key ----
            var key = _config["Deploy:ApiKey"];
            if (string.IsNullOrEmpty(key) || key.Length < 24)
                return StatusCode(503, new { error = "The deploy API is disabled: set Deploy:ApiKey (at least 24 characters) in appsettings.json." });
            if (!KeyMatches(key, Request.Headers["X-Deploy-Key"].ToString()))
            {
                await Task.Delay(500); // slow down guessing
                Audit($"DENIED bad key | ip {ClientIp()}");
                return Unauthorized(new { error = "Invalid or missing X-Deploy-Key." });
            }

            // ---- validate input (nothing is touched yet) ----
            var pool = form.Pool?.Trim();
            if (string.IsNullOrEmpty(pool)) return BadRequest(new { error = "pool is required." });
            if (string.IsNullOrWhiteSpace(form.Path)) return BadRequest(new { error = "path is required." });
            if (form.File == null || form.File.Length == 0) return BadRequest(new { error = "file is required (the archive)." });

            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(form.Path.Trim())); }
            catch { return BadRequest(new { error = "path is not valid." }); }

            var targets = _config.GetSection("Deploy:Targets").Get<List<DeployTarget>>() ?? new();
            var allowed = targets.Any(t => string.Equals(t.Pool, pool, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(t.Path)
                && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(t.Path)), full, StringComparison.OrdinalIgnoreCase));
            if (!allowed)
            {
                Audit($"DENIED not in Deploy:Targets | pool {pool} | path {full} | ip {ClientIp()}");
                return StatusCode(403, new { error = "This pool / path pair is not listed in Deploy:Targets." });
            }

            var root = Path.GetPathRoot(full);
            if (root != null && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { error = "Refusing to deploy to a drive root." });
            var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_env.ContentRootPath));
            var sep = Path.DirectorySeparatorChar;
            if (string.Equals(app, full, StringComparison.OrdinalIgnoreCase)
                || app.StartsWith(full + sep, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(app + sep, StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { error = "The deploy path overlaps with this application's own folder." });
            if (string.Equals(IisPoolService.OwnPool, pool, StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { error = "Cannot deploy to the pool this application runs in: stopping it would end this request." });
            if (!Directory.Exists(full)) return BadRequest(new { error = "The deploy path does not exist." });

            var fileName = Path.GetFileName(form.File.FileName ?? "");
            var kind = ArchiveService.KindOf(fileName);
            if (kind == null) return BadRequest(new { error = "Unsupported archive. Supported: .zip, .rar, .7z, .tar, .tar.gz, .tgz, .gz." });

            if (!TryParseExcludes(form.Exclude, out var excludes, out var exErr)) return BadRequest(new { error = exErr });

            var sem = Locks.GetOrAdd(pool, _ => new SemaphoreSlim(1, 1));
            if (!await sem.WaitAsync(0)) return Conflict(new { error = $"A deploy to pool '{pool}' is already running." });
            try { return await Run(form.File, fileName, kind, pool, full, excludes); }
            finally { sem.Release(); }
        }

        private async Task<IActionResult> Run(IFormFile file, string fileName, string kind, string pool, string target, List<string> excludes)
        {
            var sw = Stopwatch.StartNew();
            var steps = new List<string>();
            void Step(string s) => steps.Add($"{DateTime.Now:HH:mm:ss} {s}");
            var skipIis = _config.GetValue<bool>("Deploy:SkipIis"); // testing only, see README
            var poolTimeout = TimeSpan.FromSeconds(Math.Clamp(_config.GetValue("Deploy:PoolTimeoutSeconds", 60), 5, 600));
            var work = Path.Combine(_env.ContentRootPath, "App_Data", "deploy", Guid.NewGuid().ToString("N"));
            var staging = Path.Combine(work, "x");
            var who = $"ip {ClientIp()} | pool {pool} | path {target} | file {fileName} ({file.Length} bytes) | exclude [{string.Join(", ", excludes)}]";
            Audit("START " + who);

            try
            {
                // ---- phase 1: everything that can fail without hurting the running site ----
                try
                {
                    Directory.CreateDirectory(staging);
                    var archive = Path.Combine(work, "upload" + fileName[ArchiveService.StripSuffix(fileName).Length..]);
                    await using (var fs = new FileStream(archive, FileMode.CreateNew, FileAccess.Write))
                        await file.CopyToAsync(fs);
                    Step($"Archive received ({file.Length} bytes).");
                    await ArchiveService.ExtractAsync(archive, kind, staging, true, ArchiveService.StripSuffix(fileName));
                    var count = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Count();
                    if (count == 0) throw new InvalidDataException("The archive contains no files.");
                    Step($"Archive unpacked to a staging folder ({count} files). The live site has not been touched.");
                    if (!skipIis && _iis.GetState(pool) == null)
                        throw new InvalidOperationException($"Application pool '{pool}' not found.");
                }
                catch (Exception ex)
                {
                    Audit("FAILED before stopping the pool | " + who + " | " + ex.Message);
                    return BadRequest(new { ok = false, error = "Nothing was changed. " + Describe(ex), steps });
                }

                // ---- phase 2: the site is down; the pool is always started again at the end ----
                string? failure = null;
                int deleted = 0, copied = 0, skipped = 0;
                try
                {
                    if (skipIis) Step("IIS control skipped (Deploy:SkipIis).");
                    else
                    {
                        Step($"Stopping pool '{pool}'...");
                        await _iis.StopAsync(pool, poolTimeout);
                        Step("Pool stopped.");
                    }
                    deleted = Clean(target, "", excludes);
                    Step($"Deleted {deleted} items from the deploy folder (excluded paths kept).");
                    (copied, skipped) = MoveTree(staging, target, "", excludes);
                    Step($"Copied {copied} files into the deploy folder" + (skipped > 0 ? $" ({skipped} skipped because they are under an excluded path)." : "."));
                }
                catch (Exception ex)
                {
                    failure = Describe(ex);
                    Step("FAILED: " + failure);
                }

                var started = skipIis;
                if (!skipIis) // always bring the site back, also after a failed delete / copy
                {
                    try
                    {
                        Step($"Starting pool '{pool}'...");
                        await _iis.StartAsync(pool, poolTimeout);
                        Step("Pool started.");
                        started = true;
                    }
                    catch (Exception ex)
                    {
                        failure = (failure == null ? "" : failure + " | ") + "Could not start the pool: " + Describe(ex);
                        Step("FAILED: " + failure);
                    }
                }

                var secs = Math.Round(sw.Elapsed.TotalSeconds, 1);
                Audit((failure == null ? "OK " : "FAILED ") + who + $" | deleted {deleted} copied {copied} | {secs}s" + (failure == null ? "" : " | " + failure));
                if (failure == null) return Ok(new { ok = true, steps, deleted, copied, skippedExcluded = skipped, seconds = secs });
                return StatusCode(500, new
                {
                    ok = false,
                    error = failure,
                    poolRunning = started,
                    note = "The deploy folder may be partly deployed. Fix the cause and deploy again.",
                    steps
                });
            }
            finally
            {
                try { if (Directory.Exists(work)) FsController.DeletePermanently(work, true); } catch { }
            }
        }

        // ---------- file work ----------

        /// <summary>Deletes everything in <paramref name="dir"/> except excluded paths. Folders that only contain excluded paths are kept and entered.</summary>
        private static int Clean(string dir, string rel, List<string> ex)
        {
            var n = 0;
            foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList())
            {
                var r = rel == "" ? e.Name : rel + "/" + e.Name;
                if (IsExcluded(r, ex)) continue;
                var isDir = e.Attributes.HasFlag(FileAttributes.Directory);
                var isLink = e.Attributes.HasFlag(FileAttributes.ReparsePoint);
                if (isDir && !isLink && HoldsExcluded(r, ex)) { n += Clean(e.FullName, r, ex); continue; }

                Retry(() => FsController.DeletePermanently(e.FullName, isDir));
                // never trust the call: verify it is really gone
                if (isDir ? Directory.Exists(e.FullName) : System.IO.File.Exists(e.FullName))
                    throw new IOException($"Could not delete '{r}' (still exists).");
                n++;
            }
            return n;
        }

        /// <summary>Moves the staged files into the deploy folder, skipping anything at or under an excluded path.</summary>
        private static (int copied, int skipped) MoveTree(string src, string dst, string rel, List<string> ex)
        {
            int copied = 0, skipped = 0;
            foreach (var e in new DirectoryInfo(src).EnumerateFileSystemInfos().ToList())
            {
                var r = rel == "" ? e.Name : rel + "/" + e.Name;
                var to = Path.Combine(dst, e.Name);
                if (IsExcluded(r, ex)) { skipped++; continue; }
                if (e is DirectoryInfo d)
                {
                    Directory.CreateDirectory(to);
                    var (c, s) = MoveTree(d.FullName, to, r, ex);
                    copied += c; skipped += s;
                }
                else
                {
                    Retry(() => System.IO.File.Move(e.FullName, to, true)); // works across drives
                    copied++;
                }
            }
            return (copied, skipped);
        }

        // Files may stay locked for a moment after the worker process exits.
        private static void Retry(Action a)
        {
            for (var i = 1; ; i++)
            {
                try { a(); return; }
                catch (Exception ex) when (i < 6 && (ex is IOException or UnauthorizedAccessException)) { Thread.Sleep(500); }
            }
        }

        private static bool IsExcluded(string rel, List<string> ex) =>
            ex.Any(e => rel.Equals(e, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(e + "/", StringComparison.OrdinalIgnoreCase));

        private static bool HoldsExcluded(string rel, List<string> ex) =>
            ex.Any(e => e.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));

        // ---------- helpers ----------

        private static bool TryParseExcludes(string[]? raw, out List<string> list, out string error)
        {
            list = new(); error = "";
            foreach (var part in (raw ?? Array.Empty<string>()).SelectMany(s => s.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)))
            {
                var p = part.Trim().Replace('\\', '/').Trim('/');
                if (p.Length == 0) continue;
                if (Path.IsPathRooted(p) || p.Contains(':') || p.Split('/').Any(seg => seg is ".." or "." or ""))
                { error = $"Invalid exclude '{part.Trim()}': use paths relative to the deploy folder, e.g. App_Data or config/keys."; return false; }
                list.Add(p);
            }
            return true;
        }

        private static bool KeyMatches(string expected, string sent) =>
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(sent)));

        // The header can be forged (see AGENTS.md, SQL editor): used for the audit log only.
        private string ClientIp() =>
            Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? HttpContext.Connection.RemoteIpAddress?.ToString() ?? "?";

        private static string Describe(Exception ex) =>
            $"{ex.GetType().Name}: {ex.Message} (HRESULT 0x{ex.HResult:X8}) | running as: {Environment.UserName}";

        private void Audit(string line)
        {
            try
            {
                var dir = Path.Combine(_env.ContentRootPath, "logs");
                Directory.CreateDirectory(dir);
                lock (AuditLock)
                    System.IO.File.AppendAllText(Path.Combine(dir, "deploy-audit.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line.Replace('\r', ' ').Replace('\n', ' ')}{Environment.NewLine}");
            }
            catch { /* auditing must never break a deploy */ }
        }
    }
}
