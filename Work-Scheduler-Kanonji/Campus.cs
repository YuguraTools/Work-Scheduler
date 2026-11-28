namespace Work_Scheduler_Kanonji
{
    /// <summary>
    /// 教室ごとの設定。ビルド時の Campus プロパティ（Kanonji / Takase）で切り替える。
    ///   msbuild /p:Campus=Takase  → 高瀬教室用（Work-Scheduler-Takase.exe）
    /// </summary>
    internal static class Campus
    {
#if CAMPUS_TAKASE
        public const string Id = "Takase";
        public const string Name = "高瀬";
        public const string WebHost = "takase-shift.example";
#else
        public const string Id = "Kanonji";
        public const string Name = "観音寺";
        public const string WebHost = "kanonji-shift.example";
#endif

        /// <summary>exe 名・AppData のフォルダ名・二重起動防止の名前に使う</summary>
        public const string AppName = "Work-Scheduler-" + Id;

        public const string WindowTitle = "個別シフト表（EachOne " + Name + "）";
    }
}
