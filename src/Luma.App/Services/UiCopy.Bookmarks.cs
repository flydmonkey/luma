namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadBookmarkCopy()
    {
        AddFeatureCopy("bookmarks.title", "Bookmarks", "书签", "書籤", "ブックマーク", "북마크");
        AddFeatureCopy("bookmarks.add", "Add bookmark", "添加书签", "新增書籤", "ブックマークを追加", "북마크 추가");
        AddFeatureCopy("bookmarks.added", "Bookmark at {0}", "已标记 {0}", "已標記 {0}", "{0} にブックマークを追加", "{0}에 북마크 추가됨");
        AddFeatureCopy("bookmarks.current", "Add at {0}", "在 {0} 添加书签", "在 {0} 新增書籤", "{0} に追加", "{0}에 추가");
        AddFeatureCopy("bookmarks.empty", "No bookmarks yet.", "还没有书签。", "還沒有書籤。", "ブックマークはまだありません。", "북마크가 없습니다.");
        AddFeatureCopy("bookmarks.label", "Label (optional)", "备注（可选）", "備註（選填）", "メモ（任意）", "메모 (선택 사항)");
        AddFeatureCopy("bookmarks.jump", "Play from {0}", "从 {0} 播放", "從 {0} 播放", "{0} から再生", "{0}부터 재생");
        AddFeatureCopy("bookmarks.hint", "Select a time to save your changes and play from there.",
            "点击时间可保存修改并从该处播放。", "點選時間即可儲存變更並從該處播放。",
            "時刻を選ぶと変更を保存して、その位置から再生します。", "시간을 누르면 변경 사항을 저장하고 해당 지점부터 재생합니다.");
        AddFeatureCopy("bookmarks.save", "Save", "保存", "儲存", "保存", "저장");
        AddFeatureCopy("bookmarks.wait", "Add a bookmark while recording or paused.",
            "请在录制或暂停时添加书签。", "請在錄製或暫停時新增書籤。",
            "録画中または一時停止中に追加してください。", "녹화 중이거나 일시정지 상태일 때 추가하세요.");
        AddFeatureCopy("bookmarks.error", "Could not save the bookmark. {0}",
            "无法保存书签。{0}", "無法儲存書籤。{0}", "ブックマークを保存できません。{0}", "북마크를 저장할 수 없습니다. {0}");
    }
}
