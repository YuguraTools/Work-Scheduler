using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// GitHub Releases の最新版を確認し、ZIP を展開して自己更新・再起動を行う。
    /// </summary>
    internal static class AppUpdater
    {
        private const string LatestReleaseUrl = "https://api.github.com/repos/YuguraTools/Work-Scheduler/releases/latest";

        private sealed class CachedRelease
        {
            public string Tag;
            public string LatestVersion;
            public string DownloadUrl;
            public string AssetName;
        }

        private static readonly object Sync = new object();
        private static CachedRelease cachedUpdate;

        public static Version GetCurrentVersion()
        {
            return Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0, 0);
        }

        public static Version NormalizeVersion(Version v)
        {
            if (v == null) return new Version(0, 0, 0, 0);
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build),
                Math.Max(0, v.Revision));
        }

        public static string FormatVersion(Version v)
        {
            if (v == null) return "1.0.0";
            int build = Math.Max(0, v.Build);
            return v.Revision > 0
                ? $"{v.Major}.{v.Minor}.{build}.{v.Revision}"
                : $"{v.Major}.{v.Minor}.{build}";
        }

        public static string CurrentVersionText => FormatVersion(GetCurrentVersion());

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient { Timeout = timeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Campus.AppName + "/" + CurrentVersionText);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public static async Task<Dictionary<string, object>> CheckForUpdateAsync()
        {
            string current = CurrentVersionText;
            try
            {
                string json;
                using (var client = CreateClient(TimeSpan.FromSeconds(15)))
                using (var resp = await client.GetAsync(LatestReleaseUrl).ConfigureAwait(false))
                {
                    if (resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        return new Dictionary<string, object>
                        {
                            { "status", "unavailable" },
                            { "currentVersion", current },
                            { "message", "更新情報を取得できませんでした（GitHubリポジトリが非公開になっているか、リリースがまだ公開されていません）。" },
                        };
                    }
                    resp.EnsureSuccessStatusCode();
                    json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }

                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var data = js.Deserialize<Dictionary<string, object>>(json);
                if (data == null || !data.TryGetValue("tag_name", out var tagObj))
                {
                    return new Dictionary<string, object>
                    {
                        { "status", "unavailable" },
                        { "currentVersion", current },
                        { "message", "更新情報（タグ名）を読み取れませんでした。" },
                    };
                }

                string tag = (tagObj as string ?? "").Trim();
                string verText = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
                if (!Version.TryParse(verText, out var remoteRaw))
                {
                    return new Dictionary<string, object>
                    {
                        { "status", "error" },
                        { "currentVersion", current },
                        { "message", "バージョン形式を読み取れませんでした（" + tag + "）。" },
                    };
                }

                Version remoteVer = NormalizeVersion(remoteRaw);
                Version localVer = NormalizeVersion(GetCurrentVersion());
                string latestStr = FormatVersion(remoteVer);

                string assetPrefix = Campus.AppName + "-";
                string downloadUrl = null;
                string assetName = null;

                if (data.TryGetValue("assets", out var assetsObj) && assetsObj is IEnumerable assets)
                {
                    foreach (var item in assets)
                    {
                        if (!(item is Dictionary<string, object> asset)) continue;
                        string name = asset.TryGetValue("name", out var nObj) ? nObj as string : null;
                        string url = asset.TryGetValue("browser_download_url", out var uObj) ? uObj as string : null;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
                        if (name.StartsWith(assetPrefix, StringComparison.OrdinalIgnoreCase) &&
                            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            assetName = name;
                            downloadUrl = url;
                            break;
                        }
                    }
                }

                if (remoteVer > localVer)
                {
                    if (string.IsNullOrEmpty(downloadUrl))
                    {
                        lock (Sync) cachedUpdate = null;
                        return new Dictionary<string, object>
                        {
                            { "status", "unavailable" },
                            { "currentVersion", current },
                            { "latestVersion", latestStr },
                            { "tag", tag },
                            { "message", "新しいバージョン（" + tag + "）は公開されていますが、" + Campus.AppName + " 用の更新ファイル（.zip）が見つかりませんでした。" },
                        };
                    }

                    lock (Sync)
                    {
                        cachedUpdate = new CachedRelease
                        {
                            Tag = tag,
                            LatestVersion = latestStr,
                            DownloadUrl = downloadUrl,
                            AssetName = assetName,
                        };
                    }

                    return new Dictionary<string, object>
                    {
                        { "status", "update_available" },
                        { "currentVersion", current },
                        { "latestVersion", latestStr },
                        { "tag", tag },
                        { "assetName", assetName },
                    };
                }

                lock (Sync) cachedUpdate = null;
                return new Dictionary<string, object>
                {
                    { "status", "up_to_date" },
                    { "currentVersion", current },
                    { "latestVersion", latestStr },
                    { "tag", tag },
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "status", "error" },
                    { "currentVersion", current },
                    { "message", "更新を確認できませんでした。インターネット接続を確認してください。（詳細：" + ex.Message + "）" },
                };
            }
        }

        public static async Task ApplyUpdateAsync(Action<string> reportStatus)
        {
            CachedRelease rel;
            lock (Sync) rel = cachedUpdate;

            if (rel == null)
            {
                var check = await CheckForUpdateAsync().ConfigureAwait(false);
                if (!check.TryGetValue("status", out var st) || (st as string) != "update_available")
                {
                    string msg = check.TryGetValue("message", out var m) && m is string ms && !string.IsNullOrEmpty(ms)
                        ? ms
                        : "利用可能な更新が見つかりませんでした。";
                    throw new InvalidOperationException(msg);
                }
                lock (Sync) rel = cachedUpdate;
            }

            if (rel == null || string.IsNullOrEmpty(rel.DownloadUrl) ||
                !rel.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("更新ファイルのダウンロード先が無効です。");
            }

            string updateRoot = Path.Combine(DataStore.BackupRoot, "Update");
            string zipPath = Path.Combine(updateRoot, "package.zip");
            string extractDir = Path.Combine(updateRoot, "extracted");

            if (File.Exists(zipPath)) File.Delete(zipPath);
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            Directory.CreateDirectory(updateRoot);

            reportStatus?.Invoke("更新ファイルをダウンロード中…");
            using (var client = CreateClient(TimeSpan.FromMinutes(3)))
            using (var resp = await client.GetAsync(rel.DownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                using (var fs = File.Create(zipPath))
                {
                    await resp.Content.CopyToAsync(fs).ConfigureAwait(false);
                }
            }

            reportStatus?.Invoke("更新ファイルを展開中…");
            ZipFile.ExtractToDirectory(zipPath, extractDir);

            string exeName = Campus.AppName + ".exe";
            string foundExe = Directory.GetFiles(extractDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrEmpty(foundExe))
            {
                throw new InvalidDataException("更新ファイルの中に " + exeName + " が見つかりませんでした。");
            }

            string sourceDir = Path.GetDirectoryName(foundExe);
            string targetDir = DataStore.ExeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string launchExe = Path.Combine(targetDir, exeName);

            reportStatus?.Invoke("データを保存して再起動しています…");
            DataStore.FlushAndWait();

            string scriptPath = Path.Combine(updateRoot, "apply-update.ps1");
            string scriptContent = @"param(
    [int]$WaitPid,
    [string]$SourceDir,
    [string]$TargetDir,
    [string]$LaunchExe
)

for ($i = 0; $i -lt 150; $i++) {
    if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 200
}
Start-Sleep -Milliseconds 600

$copied = $false
$lastErr = ''
for ($attempt = 0; $attempt -lt 15; $attempt++) {
    try {
        Get-ChildItem -LiteralPath $SourceDir -Force | Where-Object { $_.Name -ne '" + DataStore.DataFolderName + @"' } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $TargetDir -Recurse -Force
        }
        $copied = $true
        break
    } catch {
        $lastErr = $_.Exception.Message
        Start-Sleep -Milliseconds 500
    }
}

try { Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'extracted') -Recurse -Force -ErrorAction SilentlyContinue } catch {}
try { Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'package.zip') -Force -ErrorAction SilentlyContinue } catch {}

if (-not $copied) {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show(
        ""更新ファイルのコピーに失敗しました。`n`n詳細："" + $lastErr,
        ""個別シフト表"",
        [System.Windows.MessageBoxButton]::OK,
        [System.Windows.MessageBoxImage]::Warning
    ) | Out-Null
    exit 1
}

if (Test-Path -LiteralPath $LaunchExe) {
    Start-Process -FilePath $LaunchExe -WorkingDirectory $TargetDir
}
";
            // Windows PowerShell 5.1 は UTF-8 BOM 付きでないと日本語パスを正しく解釈できない
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(true));

            int pid = Process.GetCurrentProcess().Id;
            string args = string.Join(" ",
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy", "Bypass",
                "-WindowStyle", "Hidden",
                "-File", "\"" + scriptPath + "\"",
                "-WaitPid", pid.ToString(),
                "-SourceDir", "\"" + sourceDir + "\"",
                "-TargetDir", "\"" + targetDir + "\"",
                "-LaunchExe", "\"" + launchExe + "\"");

            Process.Start(new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
    }
}
