using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Threading;

namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// シフトデータの保存先を管理する。
    /// ・メイン：実行ファイルと同じ場所の「シフトデータ」フォルダ（USB 想定）
    /// ・バックアップ：%LOCALAPPDATA%\Work-Scheduler-（教室）\Backup（このパソコン）
    /// ・履歴：%LOCALAPPDATA%\Work-Scheduler-（教室）\History（上書き前のデータや毎日のスナップショット）
    /// （教室）は Kanonji / Takase。教室ごとに分けるので、同じパソコンで両方使っても混ざらない。
    /// </summary>
    internal static class DataStore
    {
        public const string AppFolderName = Campus.AppName;
        public const string DataFolderName = "シフトデータ";

        private const string DataFile = "data.json";
        private const string TemplateFile = "template.txt";
        private const string InfoFile = "info.json";
        private const int HistoryKeep = 60;
        private const string Caption = "個別シフト表";

        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        /// <summary>画面（JavaScript）側のキー → ファイル名</summary>
        private static readonly Dictionary<string, string> KeyFiles = new Dictionary<string, string>
        {
            { "data", DataFile },
            { "tpl", TemplateFile },
        };

        public static string ExeDir => AppDomain.CurrentDomain.BaseDirectory;
        public static string PrimaryDir => Path.Combine(ExeDir, DataFolderName);
        public static string BackupRoot { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);
        public static string BackupDir => Path.Combine(BackupRoot, "Backup");
        public static string HistoryDir => Path.Combine(BackupRoot, "History");
        public static string WebViewDataDir => Path.Combine(BackupRoot, "WebView2");

        /// <summary>メイン（USB 側）に書き込めるか</summary>
        public static bool PrimaryAvailable { get; private set; }

        /// <summary>保存状態が変わったとき（null = 正常）</summary>
        public static event Action<string> StatusChanged;

        private static readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> Pending = new Dictionary<string, string>(); // 値 null = 削除
        private static readonly object Sync = new object();
        private static Task writer = Task.FromResult(0);
        private static DispatcherTimer timer;
        private static bool primaryFailed;

        // ------------------------------------------------------------------
        // 起動時の処理
        // ------------------------------------------------------------------

        /// <summary>
        /// 起動時に保存先を確認し、必要ならバックアップから復元する。false のときはアプリを終了する。
        /// </summary>
        public static bool Initialize()
        {
            Directory.CreateDirectory(BackupDir);
            Directory.CreateDirectory(HistoryDir);

            string primaryData = Path.Combine(PrimaryDir, DataFile);
            string backupData = Path.Combine(BackupDir, DataFile);
            bool primaryHas = File.Exists(primaryData);
            string backupText = ReadTextOrNull(backupData);
            bool backupValid = IsValidJson(backupText);

            PrimaryAvailable = TryPrepareDir(PrimaryDir);
            if (!PrimaryAvailable)
            {
                Warn("アプリと同じ場所に「" + DataFolderName + "」フォルダを作成・保存できません。\n" +
                     "（USB が書き込み禁止になっている可能性があります）\n\n" +
                     "このパソコンのバックアップにだけ保存して起動します。\n" + BackupDir);
            }

            if (!primaryHas)
            {
                // 同じ階層にデータがない → このパソコンのバックアップから復元
                if (backupValid && PrimaryAvailable)
                {
                    MirrorFiles(BackupDir, PrimaryDir);
                    Info("アプリと同じ場所にデータがなかったため、このパソコンのバックアップから復元しました。\n\n" +
                         "最後に保存した日時：" + Describe(ReadInfo(BackupDir)) + "\n" +
                         "復元先：" + PrimaryDir);
                }
            }
            else
            {
                string primaryText = ReadTextOrNull(primaryData);
                if (!IsValidJson(primaryText))
                {
                    if (!HandleBrokenPrimary(primaryData, backupValid)) return false;
                }
                else
                {
                    SyncPrimaryAndBackup(primaryText, backupText, backupValid);
                }
            }

            // 画面に渡すデータを読み込む（USB に書けるならメイン、書けないときは保存先と同じバックアップ）
            string source = PrimaryAvailable ? PrimaryDir : BackupDir;
            foreach (var kv in KeyFiles)
            {
                string text = ReadTextOrNull(Path.Combine(source, kv.Value));
                if (text != null) Cache[kv.Key] = text;
            }

            DailySnapshot(Path.Combine(source, DataFile));
            return true;
        }

        /// <summary>メインのデータが正常なとき：メインの内容でバックアップを上書きする</summary>
        private static void SyncPrimaryAndBackup(string primaryText, string backupText, bool backupValid)
        {
            string primaryData = Path.Combine(PrimaryDir, DataFile);
            string backupData = Path.Combine(BackupDir, DataFile);

            if (backupValid && backupText != primaryText)
            {
                // USB への保存に失敗していた場合など、パソコンのバックアップの方が新しいときは確認する
                var pInfo = ReadInfo(PrimaryDir);
                var bInfo = ReadInfo(BackupDir);
                if (bInfo.SavedAt > pInfo.SavedAt)
                {
                    var r = MessageBox.Show(
                        "このパソコンのバックアップの方が、USB のデータより新しいようです。\n" +
                        "（USB に保存できなかった変更が残っている可能性があります）\n\n" +
                        "USB のデータ：" + Describe(pInfo) + "\n" +
                        "パソコンのバックアップ：" + Describe(bInfo) + "\n\n" +
                        "［はい］パソコンのバックアップを使う（USB のデータを置き換えます）\n" +
                        "［いいえ］USB のデータを使う（パソコンのバックアップを置き換えます）\n\n" +
                        "※置き換えられる方のデータも「History」フォルダに残します。",
                        Caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
                    if (r == MessageBoxResult.Yes)
                    {
                        // USB に書けないときはバックアップをそのまま使う（Initialize で読み込み元をバックアップにする）
                        if (PrimaryAvailable)
                        {
                            ArchiveToHistory(primaryData, "USB置き換え前");
                            MirrorFiles(BackupDir, PrimaryDir);
                        }
                        return;
                    }
                }
                ArchiveToHistory(backupData, "バックアップ上書き前");
            }
            // 同じ階層にデータがある → パソコンのバックアップを上書き
            MirrorFiles(PrimaryDir, BackupDir);
        }

        /// <summary>メインのデータが壊れているとき。false = 終了する</summary>
        private static bool HandleBrokenPrimary(string primaryData, bool backupValid)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            if (backupValid)
            {
                var r = MessageBox.Show(
                    "アプリと同じ場所のデータ（" + DataFile + "）が壊れていて読み込めません。\n\n" +
                    "このパソコンのバックアップ（" + Describe(ReadInfo(BackupDir)) + "）から復元しますか？\n\n" +
                    "［はい］バックアップから復元して起動する\n［いいえ］何もせずに終了する",
                    Caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
                if (r != MessageBoxResult.Yes) return false;
                ArchiveToHistory(primaryData, "破損");
                if (PrimaryAvailable)
                {
                    TryMove(primaryData, Path.Combine(PrimaryDir, "data_破損_" + stamp + ".json"));
                    MirrorFiles(BackupDir, PrimaryDir);
                }
                return true;
            }

            var r2 = MessageBox.Show(
                "アプリと同じ場所のデータ（" + DataFile + "）が壊れていて読み込めません。\n" +
                "このパソコンにもバックアップがありません。\n\n" +
                "［はい］壊れたファイルを別名で残して、空の状態で起動する\n［いいえ］何もせずに終了する",
                Caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r2 != MessageBoxResult.Yes) return false;
            ArchiveToHistory(primaryData, "破損");
            if (PrimaryAvailable) TryMove(primaryData, Path.Combine(PrimaryDir, "data_破損_" + stamp + ".json"));
            return true;
        }

        // ------------------------------------------------------------------
        // 読み書き（画面から呼ばれる）
        // ------------------------------------------------------------------

        public static string Load(string key)
        {
            if (!KeyFiles.ContainsKey(key ?? "")) return null;
            lock (Sync) return Cache.TryGetValue(key, out var v) ? v : null;
        }

        public static void Save(string key, string value)
        {
            if (!KeyFiles.ContainsKey(key ?? "")) return;
            lock (Sync)
            {
                if (value == null) Cache.Remove(key); else Cache[key] = value;
                Pending[key] = value;
            }
            RestartTimer();
        }

        public static void Remove(string key) => Save(key, null);

        /// <summary>入力が続いても書き込みすぎないよう、少し待ってからまとめて保存する</summary>
        private static void RestartTimer()
        {
            if (timer == null)
            {
                timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                timer.Tick += (s, e) => { timer.Stop(); Flush(); };
            }
            timer.Stop();
            timer.Start();
        }

        /// <summary>保留中の変更を書き込む（バックグラウンドで順番に実行）</summary>
        public static void Flush()
        {
            Dictionary<string, string> snap;
            lock (Sync)
            {
                if (Pending.Count == 0) return;
                snap = new Dictionary<string, string>(Pending);
                Pending.Clear();
            }
            string info = MakeInfo();
            writer = writer.ContinueWith(_ => WriteSnapshot(snap, info), TaskScheduler.Default);
        }

        /// <summary>終了時：保留中の変更をすべて書き込んでから戻る</summary>
        public static void FlushAndWait()
        {
            timer?.Stop();
            Flush();
            try { writer.Wait(TimeSpan.FromSeconds(20)); } catch { }
        }

        private static void WriteSnapshot(Dictionary<string, string> snap, string info)
        {
            string primaryError = null;
            if (PrimaryAvailable)
            {
                try { WriteSet(PrimaryDir, snap, info); }
                catch (Exception ex) { primaryError = ex.Message; }
            }

            string backupError = null;
            try { WriteSet(BackupDir, snap, info); }
            catch (Exception ex) { backupError = ex.Message; }

            if (primaryError != null)
            {
                // USB に書けなかった分は次の保存時にもう一度書く
                lock (Sync)
                {
                    foreach (var kv in snap)
                        if (!Pending.ContainsKey(kv.Key)) Pending[kv.Key] = kv.Value;
                }
            }

            ReportResult(primaryError, backupError);
        }

        private static void ReportResult(string primaryError, string backupError)
        {
            var app = Application.Current;
            if (app == null) return;

            if (primaryError != null || backupError != null)
            {
                string status = primaryError != null ? "⚠ USBに保存できていません" : "⚠ バックアップに保存できていません";
                bool first = !primaryFailed;
                primaryFailed = true;
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    StatusChanged?.Invoke(status);
                    if (!first) return;
                    string msg = primaryError != null
                        ? "アプリと同じ場所（USB）にデータを保存できませんでした。\nUSB が抜けていないか確認してください。\n\n" +
                          (backupError == null ? "このパソコンのバックアップには保存できています。\n\n" : "") +
                          "詳細：" + primaryError
                        : "このパソコンのバックアップに保存できませんでした。\n\n詳細：" + backupError;
                    if (primaryError != null && backupError != null)
                        msg += "\n\nバックアップにも保存できませんでした：" + backupError;
                    MessageBox.Show(app.MainWindow, msg, Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
            else if (primaryFailed)
            {
                primaryFailed = false;
                app.Dispatcher.BeginInvoke(new Action(() => StatusChanged?.Invoke("✓ 保存できました")));
            }
        }

        private static void WriteSet(string dir, Dictionary<string, string> snap, string info)
        {
            Directory.CreateDirectory(dir);
            foreach (var kv in snap)
            {
                string path = Path.Combine(dir, KeyFiles[kv.Key]);
                if (kv.Value == null) { if (File.Exists(path)) File.Delete(path); }
                else AtomicWrite(path, kv.Value);
            }
            AtomicWrite(Path.Combine(dir, InfoFile), info);
        }

        // ------------------------------------------------------------------
        // 画面に表示する情報
        // ------------------------------------------------------------------

        public static string GetInfoJson()
        {
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "primary", PrimaryDir },
                { "primaryOk", PrimaryAvailable && !primaryFailed },
                { "backup", BackupRoot },
            });
        }

        // ------------------------------------------------------------------
        // ファイル操作の補助
        // ------------------------------------------------------------------

        private static bool TryPrepareDir(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string test = Path.Combine(dir, ".write_test");
                File.WriteAllText(test, "ok");
                File.Delete(test);
                return true;
            }
            catch { return false; }
        }

        /// <summary>from の保存ファイルで to を置き換える（from にないファイルは to からも消す）</summary>
        private static void MirrorFiles(string from, string to)
        {
            try
            {
                Directory.CreateDirectory(to);
                foreach (string name in KeyFiles.Values.Concat(new[] { InfoFile }))
                {
                    string src = Path.Combine(from, name), dst = Path.Combine(to, name);
                    if (File.Exists(src)) AtomicWrite(dst, File.ReadAllText(src, Utf8));
                    else if (File.Exists(dst)) File.Delete(dst);
                }
            }
            catch (Exception ex)
            {
                Warn("データのコピーに失敗しました。\n" + from + " → " + to + "\n\n詳細：" + ex.Message);
            }
        }

        /// <summary>一時ファイルに書いてから置き換える（書き込み途中で USB が抜けても壊れにくくする）</summary>
        private static void AtomicWrite(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, Utf8);
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); }
                catch
                {
                    File.Copy(tmp, path, true);
                    File.Delete(tmp);
                }
            }
            else
            {
                File.Move(tmp, path);
            }
        }

        private static void ArchiveToHistory(string file, string label)
        {
            try
            {
                if (!File.Exists(file)) return;
                Directory.CreateDirectory(HistoryDir);
                string dst = Path.Combine(HistoryDir, "data_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + label + ".json");
                File.Copy(file, dst, true);
                PruneHistory();
            }
            catch { /* 履歴が残せなくても起動は続ける */ }
        }

        /// <summary>1日1回、起動時のデータを履歴に残す</summary>
        private static void DailySnapshot(string file)
        {
            try
            {
                if (!File.Exists(file)) return;
                string dst = Path.Combine(HistoryDir, "data_" + DateTime.Now.ToString("yyyyMMdd") + "_毎日.json");
                if (!File.Exists(dst)) File.Copy(file, dst);
                PruneHistory();
            }
            catch { }
        }

        private static void PruneHistory()
        {
            var old = new DirectoryInfo(HistoryDir).GetFiles("data_*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(HistoryKeep);
            foreach (var f in old)
            {
                try { f.Delete(); } catch { }
            }
        }

        private static void TryMove(string from, string to)
        {
            try { File.Move(from, to); } catch { }
        }

        private static string ReadTextOrNull(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Utf8) : null; }
            catch { return null; }
        }

        private static bool IsValidJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            try
            {
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
                return js.DeserializeObject(text) is Dictionary<string, object>;
            }
            catch { return false; }
        }

        private struct SaveInfo
        {
            public DateTime SavedAt; // UTC。不明なら MinValue
            public string Machine;
        }

        private static string MakeInfo()
        {
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "savedAt", DateTime.UtcNow.ToString("o") },
                { "machine", Environment.MachineName },
            });
        }

        private static SaveInfo ReadInfo(string dir)
        {
            var info = new SaveInfo { SavedAt = DateTime.MinValue, Machine = "" };
            try
            {
                string text = ReadTextOrNull(Path.Combine(dir, InfoFile));
                if (text == null) return info;
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
                if (d.TryGetValue("savedAt", out var s) && DateTime.TryParse(s as string, null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var t))
                    info.SavedAt = t.ToUniversalTime();
                if (d.TryGetValue("machine", out var m)) info.Machine = m as string ?? "";
            }
            catch { }
            return info;
        }

        private static string Describe(SaveInfo i)
        {
            if (i.SavedAt == DateTime.MinValue) return "不明";
            string s = i.SavedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
            return string.IsNullOrEmpty(i.Machine) ? s : s + "（" + i.Machine + "）";
        }

        private static void Info(string msg) =>
            MessageBox.Show(msg, Caption, MessageBoxButton.OK, MessageBoxImage.Information);

        private static void Warn(string msg) =>
            MessageBox.Show(msg, Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
