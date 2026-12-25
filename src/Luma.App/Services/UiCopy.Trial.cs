namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadTrialCopy()
    {
        AddFeatureCopy("trial.button", "5s test", "试录 5 秒", "試錄 5 秒", "5 秒試す", "5초 테스트");
        AddFeatureCopy("trial.hint", "Record a five-second sample with the current settings, then review it.",
            "用当前设置试录 5 秒，回放后可选择保留或丢弃。", "用目前設定試錄 5 秒，回放後可選擇保留或捨棄。",
            "現在の設定で 5 秒間録画し、再生して保存するか選べます。", "현재 설정으로 5초간 녹화하고 재생한 뒤 저장 여부를 선택합니다.");
        AddFeatureCopy("trial.review", "Review test recording", "试录回放", "試錄回放", "テスト録画の再生", "테스트 녹화 재생");
        AddFeatureCopy("trial.keep", "Save to library", "保存到片库", "儲存至媒體庫", "ライブラリに保存", "보관함에 저장");
        AddFeatureCopy("trial.discard", "Discard test", "丢弃试录", "捨棄試錄", "テストを破棄", "테스트 삭제");
        AddFeatureCopy("trial.saved", "Saved {0}", "试录已保存到片库 · {0}", "試錄已儲存至媒體庫 · {0}", "保存しました · {0}", "저장됨 · {0}");
        AddFeatureCopy("trial.path", "Check the test folder {0}", "请检查试录目录 {0}", "請檢查試錄目錄 {0}", "テストフォルダーを確認してください {0}", "테스트 폴더를 확인하세요 {0}");
    }
}
