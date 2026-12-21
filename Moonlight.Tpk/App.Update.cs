using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Moonlight.Core;
using static Moonlight.Tpk.I18n;

namespace Moonlight.Tpk
{
    /// <summary>
    /// The new-version notice, as the Moonlight WebRTC client has it: once a day, a few seconds after the app opens, the
    /// list of releases on GitHub is read; a newer one is said in the list of PCs and in Settings. A TV cannot install an
    /// app by itself, so the notice says where to get it. A TV without internet access never sees an error for it.
    /// </summary>
    partial class App
    {
        const string ReleasesApi = "https://api.github.com/repos/OpenstreamCo/Vibelight-for-Tizen/releases?per_page=20";
        const string ReleasesPage = "github.com/OpenstreamCo/Vibelight-for-Tizen/releases";
        const int UpdateCheckDelayMs = 10_000;
        static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(24);

        /// <summary>This build's version: the project copies tizen-manifest.xml's version into the assembly's.</summary>
        static readonly string AppVersion = VersionText(typeof(App).Assembly.GetName().Version);

        /// <summary>A newer release found by the check (now or in the last day), or null.</summary>
        string _newVersion;
        /// <summary>The notice is shown in the list of PCs, so a check that ends during a stream waits for it.</summary>
        bool _newVersionNoticePending;

        static string VersionText(Version v) => v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        /// <summary>"v1.3.0", "1.3" and "1.3.0" are versions; pre-releases ("1.3.0-preview.1") and anything else are not.</summary>
        static Version ParseVersion(string text)
        {
            var m = Regex.Match(text ?? "", @"^v?(\d+)\.(\d+)(?:\.(\d+))?$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                               m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0);
        }

        /// <summary>The newest published release in GitHub's list (drafts and pre-releases left out), or null.</summary>
        static Version LatestRelease(string json)
        {
            Version latest = null;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) continue;
                if (!release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) continue;
                var v = ParseVersion(tag.GetString());
                if (v != null && (latest == null || v > latest)) latest = v;
            }
            return latest;
        }

        /// <summary>Started once, with the app: waits a few seconds so it never delays connecting to a PC.</summary>
        void StartUpdateCheck()
        {
            if (!_settings.CheckUpdates) return;
            string file = Path.Combine(_data, "update-check.txt");
            Background(async () =>
            {
                // The last check: when, and the newest version it found. A clock set back since then does not postpone the next one.
                DateTime last = DateTime.MinValue;
                string found = null;
                try
                {
                    var lines = File.Exists(file) ? File.ReadAllLines(file) : new string[0];
                    if (lines.Length > 0 && long.TryParse(lines[0], out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                        last = new DateTime(ticks, DateTimeKind.Utc);
                    if (lines.Length > 1) found = lines[1].Trim();
                }
                catch (Exception e) { Log.Warn("update: " + e.Message); }
                var now = DateTime.UtcNow;
                if (last <= now && now - last < UpdateCheckEvery)
                {
                    // Checked in the last day: Settings still says what it found, without a notice.
                    var cached = ParseVersion(found);
                    if (cached != null && cached > ParseVersion(AppVersion)) Post(() => _newVersion = VersionText(cached));
                    return;
                }
                await Task.Delay(UpdateCheckDelayMs);
                Version latest;
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("Vibelight/" + AppVersion);
                    http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    latest = LatestRelease(await http.GetStringAsync(ReleasesApi));
                }
                catch (Exception e)
                {
                    Log.Info("update: the check is unavailable (" + e.GetType().Name + ": " + e.Message + ")");
                    return;
                }
                try { File.WriteAllLines(file, new[] { DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture), latest == null ? "" : VersionText(latest) }); }
                catch (Exception e) { Log.Warn("update: " + e.Message); }
                if (latest == null || latest <= ParseVersion(AppVersion))
                {
                    Log.Info($"update: {AppVersion} is the latest release");
                    return;
                }
                string version = VersionText(latest);
                Log.Info($"update: Vibelight {version} is available (this is {AppVersion})");
                Post(() =>
                {
                    _newVersion = version;
                    _newVersionNoticePending = true;
                    if (_screen == "hosts") ShowNewVersionNotice();
                });
            });
        }

        /// <summary>The notice, once, in the list of PCs.</summary>
        void ShowNewVersionNotice()
        {
            if (!_newVersionNoticePending || _newVersion == null) return;
            _newVersionNoticePending = false;
            _toast.Show(T("Vibelight {0} is out. Install it with Apps2Samsung, or from {1}", _newVersion, ReleasesPage), 10000);
        }

        /// <summary>The version row in Settings: this version, and a newer one when the check found it.</summary>
        string VersionValue() => _newVersion != null ? T("{0} · {1} is out", AppVersion, _newVersion) : AppVersion;
    }
}
