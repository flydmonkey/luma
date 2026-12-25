namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadDevicePreviewCopy()
    {
        AddFeatureCopy("preview.title", "Device preview", "设备预览", "裝置預覽", "デバイスのプレビュー", "장치 미리 보기");
        AddFeatureCopy("preview.mic", "Test mic", "测试麦克风", "測試麥克風", "マイクをテスト", "마이크 테스트");
        AddFeatureCopy("preview.micStop", "Stop test", "停止测试", "停止測試", "テストを停止", "테스트 중지");
        AddFeatureCopy("preview.listen", "Listen on headphones", "耳机监听", "耳機監聽", "ヘッドホンで聴く", "헤드폰으로 듣기");
        AddFeatureCopy("preview.feedback",
            "Listening uses the default Windows output. Connect headphones first to prevent feedback.",
            "监听使用 Windows 默认输出设备。请先接好耳机，以免扬声器产生啸叫。",
            "監聽使用 Windows 預設輸出裝置。請先接上耳機，以免喇叭產生回授噪音。",
            "Windows の既定の出力を使います。ハウリング防止のため、先にヘッドホンを接続してください。",
            "Windows 기본 출력 장치로 재생합니다. 하울링을 방지하려면 헤드폰을 먼저 연결하세요.");
        AddFeatureCopy("preview.outputChanged",
            "Audio output changed. Listening is off.", "输出设备已变化，监听已关闭。", "輸出裝置已變更，監聽已關閉。",
            "出力先が変わったため、モニターを停止しました。", "출력 장치가 변경되어 모니터링을 중지했습니다.");
        AddFeatureCopy("preview.camera", "Show camera", "开启预览", "開啟預覽", "映像を表示", "카메라 켜기");
        AddFeatureCopy("preview.cameraStop", "Stop preview", "关闭预览", "關閉預覽", "表示を停止", "미리 보기 중지");
        AddFeatureCopy("preview.wait", "Connecting…", "连接中…", "連線中…", "接続中…", "연결 중…");
        AddFeatureCopy("preview.notSaved",
            "Preview stays on this device. No files are saved.", "仅在本机预览，不保存文件。", "僅在本機預覽，不儲存檔案。",
            "このデバイスでのみプレビューし、ファイルは保存しません。", "이 장치에서만 미리 보며 파일은 저장하지 않습니다.");
        AddFeatureCopy("preview.unavailable",
            "The device is unavailable. Check its connection and Windows privacy settings.",
            "设备不可用，请检查连接和 Windows 隐私权限。", "裝置無法使用，請檢查連線及 Windows 隱私權設定。",
            "デバイスを使用できません。接続と Windows のプライバシー設定を確認してください。",
            "장치를 사용할 수 없습니다. 연결 상태와 Windows 개인 정보 설정을 확인하세요.");
    }
}
