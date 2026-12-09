using Microsoft.Web.Administration;

namespace LocalDiskBrowser.Services
{
    /// <summary>Stops / starts IIS application pools (Microsoft.Web.Administration). The account the app runs as must be a local administrator.</summary>
    public class IisPoolService
    {
        /// <summary>The pool this app itself runs in (set by IIS). Stopping it would kill the running deploy.</summary>
        public static string? OwnPool => Environment.GetEnvironmentVariable("APP_POOL_ID");

        /// <summary>Started, Stopped, Starting, Stopping, ... or null when the pool does not exist.</summary>
        public string? GetState(string pool)
        {
            using var sm = new ServerManager(); // new instance each time so the state is read live
            var p = sm.ApplicationPools[pool];
            return p?.State.ToString();
        }

        public async Task StopAsync(string pool, TimeSpan timeout)
        {
            var state = GetState(pool) ?? throw new InvalidOperationException($"Application pool '{pool}' not found.");
            if (state == "Stopped") return;
            if (state != "Stopping")
            {
                using var sm = new ServerManager();
                sm.ApplicationPools[pool].Stop();
            }
            await WaitForAsync(pool, "Stopped", timeout);
        }

        public async Task StartAsync(string pool, TimeSpan timeout)
        {
            var state = GetState(pool) ?? throw new InvalidOperationException($"Application pool '{pool}' not found.");
            if (state == "Started") return;
            if (state != "Starting")
            {
                using var sm = new ServerManager();
                sm.ApplicationPools[pool].Start();
            }
            await WaitForAsync(pool, "Started", timeout);
        }

        private async Task WaitForAsync(string pool, string wanted, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                if (GetState(pool) == wanted) return;
                await Task.Delay(500);
            }
            throw new TimeoutException($"Application pool '{pool}' did not reach state {wanted} within {timeout.TotalSeconds:0} s (now {GetState(pool)}).");
        }
    }
}
