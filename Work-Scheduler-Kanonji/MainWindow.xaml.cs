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
        ///   savePdf：いま印刷用に用意してあるページ（A4縦）を、保存先を選んでもらって PDF にする
        /// </summary>
        private async void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            var js = new JavaScriptSerializer();
            Dictionary<string, object> msg;
            try { msg = js.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            if (msg == null || !msg.TryGetValue("id", out var id)) return;
            msg.TryGetValue("type", out var type);

            var reply = new Dictionary<string, object> { { "id", id } };
            try
            {
                if (type as string == "savePdf")
                {
                    msg.TryGetValue("filename", out var filename);
                    string path = await SavePdfAsync(filename as string);
                    reply["result"] = path == null ? "cancel" : "ok";
                    reply["path"] = path;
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
        }

        /// <summary>保存先を選んでもらい、印刷と同じ見た目（A4縦・余白なし・背景色あり）で PDF にする。やめたときは null</summary>
        private async System.Threading.Tasks.Task<string> SavePdfAsync(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "シフト表.pdf";
            foreach (char c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');

            var dlg = new SaveFileDialog
            {
                Title = "PDFの保存先を選んでください",
                FileName = fileName,
                DefaultExt = ".pdf",
                Filter = "PDF ファイル (*.pdf)|*.pdf",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (dlg.ShowDialog(this) != true) return null;

            var ps = env.CreatePrintSettings();
            ps.Orientation = CoreWebView2PrintOrientation.Portrait;
            ps.PageWidth = 210 / 25.4;  // A4（インチ）
            ps.PageHeight = 297 / 25.4;
            ps.MarginTop = ps.MarginBottom = ps.MarginLeft = ps.MarginRight = 0;
            ps.ShouldPrintBackgrounds = true; // 変更ありのコマの色
            ps.ShouldPrintHeaderAndFooter = false;
            ps.ScaleFactor = 1;

            bool ok = await webView.CoreWebView2.PrintToPdfAsync(dlg.FileName, ps);
            if (!ok) throw new IOException("PDFファイルを書き込めませんでした（ほかのアプリで開いていないか確認してください）。");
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
