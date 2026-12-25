namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadOrganizeCopy()
    {
        AddFeatureCopy("org.title", "Organize", "整理", "整理", "整理", "정리");
        AddFeatureCopy("org.edit", "Organize {0} items", "整理 {0} 个文件", "整理 {0} 個檔案", "{0} 件を整理", "{0}개 파일 정리");
        AddFeatureCopy("org.search", "Search names, categories or tags", "搜索文件名、分类或标签", "搜尋檔名、分類或標籤", "名前・分類・タグで検索", "파일 이름, 분류 또는 태그 검색");
        AddFeatureCopy("org.favorites", "Favorites", "收藏", "收藏", "お気に入り", "즐겨찾기");
        AddFeatureCopy("org.addFavorite", "Add to favorites", "加入收藏", "加入收藏", "お気に入りに追加", "즐겨찾기에 추가");
        AddFeatureCopy("org.removeFavorite", "Remove from favorites", "取消收藏", "取消收藏", "お気に入りから削除", "즐겨찾기에서 제거");
        AddFeatureCopy("org.category", "Category", "分类", "分類", "分類", "분류");
        AddFeatureCopy("org.categories", "All categories", "全部分类", "全部分類", "すべての分類", "모든 분류");
        AddFeatureCopy("org.uncategorized", "Uncategorized", "未分类", "未分類", "未分類", "미분류");
        AddFeatureCopy("org.newCategory", "Choose or type a category", "选择或输入分类名称", "選擇或輸入分類名稱", "分類を選択または入力", "분류 선택 또는 입력");
        AddFeatureCopy("org.setCategory", "Assign category", "设置分类", "設定分類", "分類を設定", "분류 지정");
        AddFeatureCopy("org.tags", "Tags", "标签", "標籤", "タグ", "태그");
        AddFeatureCopy("org.allTags", "All tags", "全部标签", "全部標籤", "すべてのタグ", "모든 태그");
        AddFeatureCopy("org.untagged", "No tags", "无标签", "無標籤", "タグなし", "태그 없음");
        AddFeatureCopy("org.tagHint", "Separate tags with commas", "多个标签用逗号分隔", "多個標籤以逗號分隔", "複数のタグはカンマで区切ります", "쉼표로 태그 구분");
        AddFeatureCopy("org.add", "Add tags", "添加标签", "新增標籤", "タグを追加", "태그 추가");
        AddFeatureCopy("org.remove", "Remove tags", "移除指定标签", "移除指定標籤", "指定したタグを削除", "지정한 태그 제거");
        AddFeatureCopy("org.replace", "Replace all tags", "替换全部标签", "取代所有標籤", "すべてのタグを置換", "모든 태그 바꾸기");
        AddFeatureCopy("org.keep", "Keep unchanged", "保持不变", "保持不變", "変更しない", "변경 안 함");
        AddFeatureCopy("org.clear", "Clear", "清空", "清除", "クリア", "지우기");
        AddFeatureCopy("org.save", "Save", "保存", "儲存", "保存", "저장");
        AddFeatureCopy("org.saved", "Updated {0} items", "已整理 {0} 个文件", "已整理 {0} 個檔案", "{0} 件を更新しました", "{0}개 파일 업데이트됨");
    }
}
