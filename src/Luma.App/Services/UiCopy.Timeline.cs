namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadTimelineCopy()
    {
        AddFeatureCopy("timeline.play", "Play clip", "播放选区", "播放選取範圍", "範囲を再生", "구간 재생");
        AddFeatureCopy("timeline.loop", "Loop", "循环", "循環", "ループ", "반복");
        AddFeatureCopy("timeline.start", "Start", "起点", "起點", "開始", "시작");
        AddFeatureCopy("timeline.end", "End", "终点", "終點", "終了", "끝");
        AddFeatureCopy("timeline.in", "Set in", "设为起点", "設為起點", "開始に設定", "시작 지정");
        AddFeatureCopy("timeline.out", "Set out", "设为终点", "設為終點", "終了に設定", "끝 지정");
        AddFeatureCopy("timeline.duration", "Clip length {0}", "选区时长 {0}", "片段長度 {0}", "選択時間 {0}", "구간 길이 {0}");
        AddFeatureCopy("timeline.hint",
            "Drag either end to trim. Click the strip to seek or enter hh:mm:ss.fff. Export saves a copy.",
            "拖动两端选取片段，点击时间轴定位，也可输入时分秒和毫秒。导出会保留原文件。",
            "拖曳兩端選取片段，點選時間軸定位，也可輸入時分秒和毫秒。匯出會保留原始檔案。",
            "両端をドラッグして範囲を選択します。タイムラインのクリックや時刻の入力もできます。別のファイルに保存します。",
            "양 끝을 끌어 구간을 정하세요. 시간 표시줄을 클릭하거나 시간을 입력할 수도 있습니다. 원본은 유지됩니다.");
        AddFeatureCopy("timeline.invalid",
            "Enter times within the recording. The end must be after the start. Use hh:mm:ss.fff or seconds.",
            "请输入录制范围内的时间，终点须晚于起点。支持 hh:mm:ss.fff 或秒数。",
            "請輸入錄製範圍內的時間，終點須晚於起點。支援 hh:mm:ss.fff 或秒數。",
            "録画の範囲内で、終了を開始より後にしてください。hh:mm:ss.fff または秒数で入力できます。",
            "녹화 범위 안에서 종료 시간을 시작 시간보다 늦게 지정하세요. hh:mm:ss.fff 또는 초 단위로 입력하세요.");
    }
}
