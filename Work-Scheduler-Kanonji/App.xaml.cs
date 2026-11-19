using System;
using System.Threading;
using System.Windows;

namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// App.xaml の相互作用ロジック
    /// </summary>
    public partial class App : Application
    {
        private const string Caption = "個別シフト表";
        private Mutex singleInstance;
        private bool ownsMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // 起動前の確認メッセージを閉じても終了しないようにする
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 同じデータを2つの画面で同時に書き換えないよう、二重起動を防ぐ
            singleInstance = new Mutex(true, "Work-Scheduler-Kanonji_SingleInstance", out ownsMutex);
            if (!ownsMutex)
            {
                MessageBox.Show("個別シフト表はすでに起動しています。", Caption,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (s, ex) =>
            {
                MessageBox.Show("予期しないエラーが発生しました。\n\n詳細：" + ex.Exception.Message, Caption,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            bool ok;
            try
            {
                ok = DataStore.Initialize();
            }
            catch (Exception ex)
            {
                MessageBox.Show("データの準備中にエラーが発生しました。\n\n詳細：" + ex.Message, Caption,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                ok = false;
            }
            if (!ok)
            {
                Shutdown();
                return;
            }

            var window = new MainWindow();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            DataStore.FlushAndWait();
            if (ownsMutex) singleInstance.ReleaseMutex();
            singleInstance?.Dispose();
            base.OnExit(e);
        }
    }
}
