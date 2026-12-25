namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadUpdatesCopy()
    {
        AddFeatureCopy("updates.auto", "Check automatically", "自动检查更新", "自動檢查更新", "自動で確認", "자동 확인");
        AddFeatureCopy("updates.hint", "Check GitHub once a day. Downloads are manual.", "每天从 GitHub 检查一次，仅提示，不自动下载。", "每天向 GitHub 檢查一次，不自動下載。", "GitHub で毎日確認。自動ダウンロードはしません。", "매일 GitHub에서 확인합니다. 자동 다운로드하지 않습니다.");
        AddFeatureCopy("updates.open", "View release", "查看新版", "檢視新版", "リリースを見る", "릴리스 보기");
        AddFeatureCopy("updates.check", "Check for updates", "检查更新", "檢查更新", "更新を確認", "업데이트 확인");
        AddFeatureCopy("updates.new", "Version {0} is available under Settings → About.", "发现新版 {0}，可在设置 → 关于中查看。", "發現新版 {0}，請到設定 → 關於查看。", "設定 → バージョン情報から {0} を確認できます。", "설정 → 정보에서 새 버전 {0}을 확인하세요.");
        AddFeatureCopy("updates.latest", "Up to date", "已是最新版本", "已是最新版本", "最新です", "최신 버전입니다");
        AddFeatureCopy("updates.failed", "Could not check for updates. Try again later.", "检查更新失败，请稍后再试。", "無法檢查更新，請稍後再試。", "更新を確認できませんでした。", "업데이트 확인에 실패했습니다.");
    }
}
