using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// 元の HTML（Web/index.html を埋め込み）を WebView2 で表示するメイン画面。
    /// </summary>
    public partial class MainWindow : Window
    {
        private const string AppHost = Campus.WebHost;
        private const string AppUrl = "https://" + AppHost + "/index.html";

        // テキスト入力欄で使う編集系メニューだけを残す
        private static readonly string[] AllowedMenuItems =
            { "undo", "redo", "cut", "copy", "paste", "pasteAndMatchStyle", "selectAll" };

        private CoreWebView2Environment env;

        public MainWindow()
        {
            InitializeComponent();
            Title = Campus.WindowTitle;
            Loaded += async (s, e) => await InitWebViewAsync();
            Closing += (s, e) => DataStore.FlushAndWait();
            DataStore.StatusChanged += ShowStatus;
        }

        private async System.Threading.Tasks.Task InitWebViewAsync()
        {
            try
            {
                // WebView2 の作業フォルダは USB ではなくこのパソコン（AppData）に置く
                env = await CoreWebView2Environment.CreateAsync(null, DataStore.WebViewDataDir);
                await webView.EnsureCoreWebView2Async(env);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                MessageBox.Show(this,
                    "画面の表示に必要な「Microsoft Edge WebView2 ランタイム」がこのパソコンに入っていません。\n\n" +
                    "次のページから「エバーグリーン ブートストラップ」をダウンロードしてインストールしてから、もう一度起動してください。\n" +
                    "https://developer.microsoft.com/ja-jp/microsoft-edge/webview2/",
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
                Close();
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "画面を表示できませんでした。\n\n詳細：" + ex.Message,
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
                Close();
                return;
            }

            var core = webView.CoreWebView2;
            var st = core.Settings;
#if DEBUG
            st.AreDevToolsEnabled = true;
#else
            st.AreDevToolsEnabled = false;
#endif
            st.AreBrowserAcceleratorKeysEnabled = false; // F5（再読み込み）・Ctrl+P などブラウザの機能を無効化
            st.IsStatusBarEnabled = false;
            st.IsPasswordAutosaveEnabled = false;
            st.IsGeneralAutofillEnabled = false;

            core.AddHostObjectToScript("storage", new StorageBridge());

            core.AddWebResourceRequestedFilter("https://" + AppHost + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.ContextMenuRequested += OnContextMenuRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            core.Navigate(AppUrl);
        }

        /// <summary>埋め込んだ index.html を返す</summary>
        private void OnWebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var uri = new Uri(e.Request.Uri);
            if (uri.AbsolutePath == "/" || uri.AbsolutePath == "/index.html")
            {
                var ms = new MemoryStream();
                using (var rs = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html"))
                    rs.CopyTo(ms);
                ms.Position = 0;
                e.Response = env.CreateWebResourceResponse(ms, 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            }
            else
            {
                e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
            }
        }

        /// <summary>アプリの画面以外へは移動しない（外部のページは既定のブラウザで開く）</summary>
        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) return;
            if (uri.Host == AppHost || uri.Scheme == "about" || uri.Scheme == "data" || uri.Scheme == "blob") return;
            e.Cancel = true;
            OpenExternal(uri);
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) OpenExternal(uri);
        }

        private static void OpenExternal(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }

        /// <summary>「ファイルに保存」などのダウンロードは保存先を選んでもらう</summary>
        private void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            var deferral = e.GetDeferral();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                using (deferral)
                {
                    string name = Path.GetFileName(e.ResultFilePath);
                    string ext = Path.GetExtension(name);
                    var dlg = new SaveFileDialog
                    {
                        Title = "保存先を選んでください",
                        FileName = name,
                        Filter = (string.IsNullOrEmpty(ext) ? "" : ext.TrimStart('.').ToUpper() + " ファイル (*" + ext + ")|*" + ext + "|")
                                 + "すべてのファイル (*.*)|*.*",
                        InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    };
                    if (dlg.ShowDialog(this) == true)
                    {
                        e.ResultFilePath = dlg.FileName;
                        e.Handled = true; // ブラウザのダウンロード表示は出さない
                    }
                    else
                    {
                        e.Cancel = true;
                    }
                }
            }));
        }

        /// <summary>
        /// 画面（JavaScript）からの頼みごと。{type, id, ...} を受け取り、終わったら同じ id をつけて返事を送る。
        ///   saveDocx：シフト表の Word ファイル（.docx、Base64）を保存先を選んでもらって保存する
        ///   getVersion / checkUpdate / applyUpdate：GitHub Releases を使ったアプリバージョンの確認と更新
        /// </summary>
        private async void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> msg;
            try { msg = js.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            if (msg == null || !msg.TryGetValue("id", out var id)) return;
            msg.TryGetValue("type", out var type);

            var reply = new Dictionary<string, object> { { "id", id } };
            bool shouldShutdown = false;
            try
            {
                string reqType = type as string;
                if (reqType == "saveDocx")
                {
                    msg.TryGetValue("filename", out var filename);
                    msg.TryGetValue("data", out var data);
                    string path = SaveDocx(filename as string, data as string);
                    reply["result"] = path == null ? "cancel" : "ok";
                    reply["path"] = path;
                }
                else if (reqType == "getVersion")
                {
                    reply["result"] = "ok";
                    reply["currentVersion"] = AppUpdater.CurrentVersionText;
                }
                else if (reqType == "checkUpdate")
                {
                    var res = await AppUpdater.CheckForUpdateAsync();
                    foreach (var kv in res) reply[kv.Key] = kv.Value;
                    reply["result"] = "ok";
                }
                else if (reqType == "applyUpdate")
                {
                    await AppUpdater.ApplyUpdateAsync(ShowStatus);
                    reply["result"] = "ok";
                    shouldShutdown = true;
                }
                else
                {
                    reply["result"] = "error";
                    reply["message"] = "unknown request";
                }
            }
            catch (Exception ex)
            {
                reply["result"] = "error";
                reply["message"] = ex.Message;
            }
            try { webView.CoreWebView2?.PostWebMessageAsJson(js.Serialize(reply)); } catch { }
            if (shouldShutdown)
            {
                await System.Threading.Tasks.Task.Delay(150);
                Application.Current?.Shutdown();
            }
        }

        /// <summary>保存先を選んでもらい、Word ファイル（.docx）を書き込む。やめたときは null</summary>
        private string SaveDocx(string fileName, string base64Data)
        {
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "シフト表.docx";
            foreach (char c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');
            if (string.IsNullOrEmpty(base64Data)) throw new ArgumentException("Wordファイルのデータが空です。");

            var dlg = new SaveFileDialog
            {
                Title = "Wordファイルの保存先を選んでください",
                FileName = fileName,
                DefaultExt = ".docx",
                Filter = "Word 文書 (*.docx)|*.docx",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (dlg.ShowDialog(this) != true) return null;

            byte[] bytes = Convert.FromBase64String(base64Data);
            try
            {
                File.WriteAllBytes(dlg.FileName, bytes);
            }
            catch (IOException ex)
            {
                throw new IOException("Wordファイルを書き込めませんでした（Wordなどのアプリで開いたままになっていないか確認してください）。", ex);
            }
            return dlg.FileName;
        }

        /// <summary>右クリックメニュー：「戻る」「再読み込み」などブラウザの項目を出さない</summary>
        private void OnContextMenuRequested(object sender, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            var items = e.MenuItems;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                if (!AllowedMenuItems.Contains(items[i].Name)) items.RemoveAt(i);
            }
            // 区切り線だけ残ったら消す
            while (items.Count > 0 && items[0].Kind == CoreWebView2ContextMenuItemKind.Separator) items.RemoveAt(0);
            while (items.Count > 0 && items[items.Count - 1].Kind == CoreWebView2ContextMenuItemKind.Separator) items.RemoveAt(items.Count - 1);
            if (items.Count == 0) e.Handled = true;
        }

        /// <summary>保存状態を画面右上の表示欄に出す</summary>
        private async void ShowStatus(string text)
        {
            if (webView?.CoreWebView2 == null) return;
            string js = new JavaScriptSerializer().Serialize(text ?? "");
            try { await webView.CoreWebView2.ExecuteScriptAsync("typeof setStatus==='function'&&setStatus(" + js + ")"); }
            catch { }
        }
    }
}
