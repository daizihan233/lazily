using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Downloads newly subscribed workshop items without the Steam client.
    /// steamcmd keeps its own login session after the first interactive sign in,
    /// so only the very first download needs the user to type a password.
    /// </summary>
    public static class SteamCmd
    {
        public const string ExecutableName = "steamcmd.exe";

        /// <summary>Bundled copy first, then plugin folder, then PATH.</summary>
        public static string FindSteamCmd(string explicitPath = null)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new[]
            {
                explicitPath,
                Path.Combine(baseDir, "plugins", "steamcmd", ExecutableName),
                Path.Combine(baseDir, "..", "..", "plugins", "steamcmd", ExecutableName),
                Environment.GetEnvironmentVariable("STEAMCMD_PATH"),
            };
            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    var candidate = Path.Combine(dir.Trim(), ExecutableName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
            return null;
        }

        /// <summary>
        /// Downloads one workshop item with no credentials, relying on steamcmd's cached session.
        /// Call HasCachedSessionAsync first to know whether that will work.
        /// Returns the process exit code; non-zero usually means auth or subscription failure.
        /// </summary>
        public static Task<int> DownloadAsync(string steamCmdPath, string accountName, string itemId,
            Action<string> log, CancellationToken token)
            => DownloadAsync(steamCmdPath, accountName, null, null, itemId, log, token);

        /// <summary>
        /// True when steamcmd can sign this account in from its own cached session, so no password
        /// is needed. Probes with a login-and-quit run instead of trusting the token file: the
        /// cached refresh token can expire while the file still looks populated.
        /// </summary>
        public static async Task<bool> HasCachedSessionAsync(string steamCmdPath, string accountName,
            CancellationToken token, int timeoutMs = 60000)
        {
            if (string.IsNullOrWhiteSpace(accountName))
                return true; // anonymous needs no session

            var output = new System.Text.StringBuilder();
            var info = new ProcessStartInfo
            {
                FileName = steamCmdPath,
                Arguments = "+login " + accountName + " +quit",
                WorkingDirectory = Path.GetDirectoryName(steamCmdPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using (var process = Process.Start(info))
            {
                if (process == null)
                    return false;

                process.OutputDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data != null) output.AppendLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                // No password is written: a cached session does not prompt, an expired one hits
                // end-of-input and gives up instead of waiting for a human forever.
                process.StandardInput.Close();

                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!process.HasExited)
                {
                    if (token.IsCancellationRequested || DateTime.UtcNow > deadline)
                    {
                        try { process.Kill(); } catch { }
                        return false;
                    }
                    await Task.Delay(250).ConfigureAwait(false);
                }

                if (process.ExitCode != 0)
                    return false;

                var text = output.ToString();
                // This project targets an older framework: only the ordinal IndexOf overload exists.
                return text.IndexOf("Cached credentials not found", StringComparison.OrdinalIgnoreCase) < 0
                    && text.IndexOf("Invalid Password", StringComparison.OrdinalIgnoreCase) < 0
                    && text.IndexOf("password:", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }

        /// <summary>
        /// Downloads one workshop item. Runs headless: the password, when one was supplied, is piped
        /// through stdin (steamcmd reads it from the prompt), so no console window ever appears.
        /// A session that is already cached needs no password at all.
        /// Returns the process exit code; non-zero usually means auth or subscription failure.
        /// </summary>
        public static async Task<int> DownloadAsync(string steamCmdPath, string accountName, string password,
            string steamGuardCode, string itemId, Action<string> log, CancellationToken token)
        {
            var logLine = log ?? (_ => { });
            var workDir = Path.GetDirectoryName(steamCmdPath);
            var args = new System.Text.StringBuilder();
            if (!string.IsNullOrWhiteSpace(accountName))
                args.Append("+login ").Append(accountName).Append(' ');
            else
                args.Append("+login anonymous ");
            args.Append("+workshop_download_item ").Append(SteamLibrary.WallpaperEngineAppId).Append(' ').Append(itemId);
            args.Append(" +quit");

            // Always headless: callers confirm a cached session (or collect a password) first, so
            // nothing here should ever need a human at a console. Showing a console window made
            // every download look like it demanded a fresh login.
            var info = new ProcessStartInfo
            {
                FileName = steamCmdPath,
                Arguments = args.ToString(),
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            logLine("Running steamcmd " + args);
            using (var process = Process.Start(info))
            {
                if (process == null)
                    return -1;

                if (!string.IsNullOrEmpty(password))
                    process.StandardInput.WriteLine(password);
                // Accounts with the mobile authenticator get a second prompt for the current
                // code. It is answered from the same stdin, so the stream must stay open until
                // the process exits; closing it here made every 2FA login fail.
                if (!string.IsNullOrEmpty(steamGuardCode))
                    process.StandardInput.WriteLine(steamGuardCode);

                process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) logLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) logLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                // +quit makes steamcmd exit by itself; no further input is expected.
                process.StandardInput.Close();

                while (!process.HasExited)
                {
                    if (token.IsCancellationRequested)
                    {
                        try { process.Kill(); } catch { }
                        token.ThrowIfCancellationRequested();
                    }
                    await Task.Delay(500).ConfigureAwait(false);
                }
                logLine("steamcmd exited with code " + process.ExitCode);
                return process.ExitCode;
            }
        }

        /// <summary>Folder steamcmd writes workshop content into, if it downloaded anything.</summary>
        public static string GetDownloadedItemFolder(string steamCmdPath, string itemId)
        {
            var workDir = Path.GetDirectoryName(steamCmdPath);
            return Path.Combine(workDir, "steamapps", "workshop", "content",
                SteamLibrary.WallpaperEngineAppId, itemId);
        }
    }
}
