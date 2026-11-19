using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// 画面（JavaScript）から chrome.webview.hostObjects.storage として呼び出す保存用オブジェクト。
    /// 元の HTML では localStorage に保存していた内容を、ここ経由でファイルに保存する。
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDual)]
    public class StorageBridge
    {
        /// <summary>key: "data"（シフトデータ）または "tpl"（お知らせ用紙の画像）</summary>
        public string Load(string key) => DataStore.Load(key);

        public void Save(string key, string value) => DataStore.Save(key, value);

        public void Remove(string key) => DataStore.Remove(key);

        /// <summary>保存先の情報（JSON 文字列）</summary>
        public string GetInfo() => DataStore.GetInfoJson();

        /// <summary>which: "data"（USB 側）または "backup"（このパソコン）</summary>
        public void OpenFolder(string which)
        {
            string dir = which == "backup" ? DataStore.BackupRoot : DataStore.PrimaryDir;
            if (!Directory.Exists(dir)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
        }
    }
}
