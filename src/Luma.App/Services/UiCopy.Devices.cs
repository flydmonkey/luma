namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadDevicesCopy()
    {
        AddFeatureCopy("devices.approval", "Approve each browser", "逐台审批", "逐台審批", "端末ごとに承認", "기기별 승인");
        AddFeatureCopy("devices.approvalHint", "Requires a key and local approval. Changing this signs out all browsers and enabling it blocks key-only API access.", "需设置密钥并在电脑上授权。切换会注销所有浏览器，开启后不接受仅凭密钥的 API 请求。", "需設定金鑰並在電腦授權。切換會登出所有瀏覽器，開啟後停用僅憑金鑰的 API。", "キーと PC での承認が必要です。切替で全端末がログアウトし、有効時はキーのみの API を拒否します。", "키와 PC 승인이 필요합니다. 변경하면 모든 기기가 로그아웃되며 사용 시 키 단독 API가 차단됩니다.");
        AddFeatureCopy("devices.title", "Device manager", "设备管理", "裝置管理", "デバイス管理", "기기 관리");
        AddFeatureCopy("devices.hint", "Check the code before granting access. Lists browser sessions signed in with a key.", "授权前核对手机上的编号。仅列出通过密钥登录的浏览器会话。", "授權前核對手機上的編號。僅列出用金鑰登入的瀏覽器。", "キーでログインしたブラウザーの番号を確認してください。", "키로 로그인한 브라우저의 번호를 확인하세요.");
        AddFeatureCopy("devices.preview", "Allow live primary display preview", "允许主屏实时预览", "允許主螢幕即時預覽", "メイン画面のプレビュー", "주 화면 미리 보기 허용");
        AddFeatureCopy("devices.previewHint", "Requires a key and Manage access. Shares the entire primary display at up to 2 fps.", "需要密钥和管理权限。共享整个主显示器，每秒最多两帧。", "需金鑰及管理權限。分享整個主螢幕，每秒最多兩幀。", "キーと管理権限が必要です。メイン画面全体を最大 2 fps で共有します。", "키 및 관리 권한이 필요합니다. 전체 주 화면을 최대 2 fps로 공유합니다.");
        AddFeatureCopy("devices.empty", "No browser sessions", "暂无浏览器会话", "暫無瀏覽器連線", "接続なし", "연결 없음");
        AddFeatureCopy("devices.pending", "Awaiting approval", "待审批", "待審批", "承認待ち", "승인 대기");
        AddFeatureCopy("devices.seen", "Last active {0}", "最近活动 {0}", "最近活動 {0}", "最終アクセス {0}", "최근 활동 {0}");
        AddFeatureCopy("devices.approve", "Approve", "授权", "授權", "承認", "승인");
        AddFeatureCopy("devices.reject", "Reject", "拒绝", "拒絕", "拒否", "거절");
        AddFeatureCopy("devices.apply", "Apply", "应用", "套用", "適用", "적용");
        AddFeatureCopy("devices.revoke", "Revoke", "撤销", "撤銷", "取り消す", "해지");
    }
}
