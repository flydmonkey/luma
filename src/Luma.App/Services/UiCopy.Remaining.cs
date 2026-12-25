namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadRemainingCopy()
    {
        AddFeatureCopy("remaining.unknown", "Time unknown", "剩余时间未知", "剩餘時間未知", "残り時間不明", "남은 시간 알 수 없음");
        AddFeatureCopy("remaining.full", "Low space", "空间不足", "空間不足", "空き容量不足", "공간 부족");
        AddFeatureCopy("remaining.short", "<1 min left", "剩余不足 1 分钟", "剩餘不足 1 分鐘", "残り1分未満", "1분 미만 남음");
        AddFeatureCopy("remaining.minutes", "~{0} min left", "约剩 {0} 分钟", "約剩 {0} 分鐘", "残り約{0}分", "약 {0}분 남음");
        AddFeatureCopy("remaining.hours", "~{0}h {1}m left", "约剩 {0}时{1}分", "約剩 {0}時{1}分",
            "残り約{0}時間{1}分", "약 {0}시간 {1}분 남음");
        AddFeatureCopy("remaining.days", "~{0}d {1}h left", "约剩 {0}天{1}时", "約剩 {0}天{1}時",
            "残り約{0}日{1}時間", "약 {0}일 {1}시간 남음");
        AddFeatureCopy("remaining.details", "{0} free · {1} reserved · {2:N0} kb/s",
            "可用 {0} · 预留 {1} · {2:N0} kb/s", "可用 {0} · 預留 {1} · {2:N0} kb/s",
            "空き {0} · 確保 {1} · {2:N0} kb/s", "여유 {0} · 확보 {1} · {2:N0} kb/s");
        AddFeatureCopy("remaining.low", "Only {0} free. {1}.", "仅余 {0}，{1}。", "僅餘 {0}，{1}。",
            "空き容量は{0}です。{1}。", "여유 공간이 {0}입니다. {1}.");
    }
}
