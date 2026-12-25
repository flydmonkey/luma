namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadBatchCopy()
    {
        AddFeatureCopy("batch.compress", "Batch compress", "批量压缩", "批次壓縮", "一括圧縮", "일괄 압축");
        AddFeatureCopy("batch.export", "Batch export", "批量导出", "批次匯出", "一括書き出し", "일괄 내보내기");
        AddFeatureCopy("batch.rename", "Batch rename", "批量重命名", "批次重新命名", "一括名前変更", "일괄 이름 변경");
        AddFeatureCopy("batch.prefix", "Name prefix", "文件名前缀", "檔名前綴", "ファイル名の先頭", "파일 이름 접두사");
        AddFeatureCopy("batch.first", "Start at", "起始编号", "起始編號", "開始番号", "시작 번호");
        AddFeatureCopy("batch.compressHint",
            "Save compressed copies alongside the originals.", "压缩副本保存在原文件旁，保留原文件。",
            "將壓縮副本儲存在原始檔案旁，保留原始檔。", "元のファイルと同じ場所に圧縮したコピーを保存します。",
            "원본을 유지하고 같은 폴더에 압축한 사본을 저장합니다.");
        AddFeatureCopy("batch.exportHint",
            "Keep the original formats. Existing names get a numbered suffix.", "保留原格式。遇到同名文件时，自动为副本添加编号。",
            "保留原始格式。遇到同名檔案時，自動為副本加上編號。", "元の形式で保存します。同名のファイルがある場合は末尾に番号を付けます。",
            "원래 형식을 유지합니다. 같은 이름이 있으면 사본에 번호를 붙입니다.");
        AddFeatureCopy("batch.renameHint",
            "Number in library order. Conflicting names are skipped.", "按片库当前顺序编号，跳过存在冲突的文件名。",
            "依媒體庫目前的順序編號，略過有衝突的檔名。", "ライブラリの表示順に番号を付け、同名のファイルはスキップします。",
            "라이브러리 순서로 번호를 붙이고 이름이 충돌하는 파일은 건너뜁니다.");
        AddFeatureCopy("batch.preview", "{0} selected across all pages · {1} ready · {2} skipped",
            "跨页选中 {0} 个 · 可处理 {1} 个 · 跳过 {2} 个", "跨頁選取 {0} 個 · 可處理 {1} 個 · 略過 {2} 個",
            "全ページで {0} 件選択 · 処理可能 {1} 件 · スキップ {2} 件", "전체 페이지에서 {0}개 선택 · 처리 가능 {1}개 · 건너뜀 {2}개");
        AddFeatureCopy("batch.checking", "Checking files…", "正在检查文件…", "正在檢查檔案…", "ファイルを確認中…", "파일 확인 중…");
        AddFeatureCopy("batch.unchanged", "Already named", "名称相同", "名稱相同", "変更なし", "이름이 동일함");
        AddFeatureCopy("batch.changed", "File changed", "文件已变更", "檔案已變更", "ファイルが変更されました", "파일이 변경됨");
        AddFeatureCopy("batch.skipped", "Skipped", "已跳过", "已略過", "スキップ", "건너뜀");
        AddFeatureCopy("batch.cancelling", "Cancelling…", "正在取消…", "正在取消…", "キャンセル中…", "취소 중…");
        AddFeatureCopy("batch.summary", "{0} completed · {1} failed · {2} skipped · {3} cancelled",
            "成功 {0} 个 · 失败 {1} 个 · 跳过 {2} 个 · 取消 {3} 个",
            "成功 {0} 個 · 失敗 {1} 個 · 略過 {2} 個 · 取消 {3} 個",
            "完了 {0} 件 · 失敗 {1} 件 · スキップ {2} 件 · キャンセル {3} 件",
            "완료 {0}개 · 실패 {1}개 · 건너뜀 {2}개 · 취소 {3}개");
    }
}
