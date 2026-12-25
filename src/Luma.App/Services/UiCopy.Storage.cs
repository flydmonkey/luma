namespace Luma.App.Services;

public static partial class UiCopy
{
    private static void LoadStorageCopy()
    {
        AddFeatureCopy("library.batch", "Batch", "批量操作", "批次操作", "一括操作", "일괄 작업");
        AddFeatureCopy("storage.title", "Library storage", "片库磁盘占用", "媒體庫磁碟用量", "ライブラリの容量", "보관함 저장 공간");
        AddFeatureCopy("storage.total", "{0} files · {1}", "{0} 个文件 · {1}", "{0} 個檔案 · {1}", "{0} ファイル · {1}", "파일 {0}개 · {1}");
        AddFeatureCopy("storage.free", "{0} free on this drive", "所在磁盘可用 {0}", "所在磁碟可用 {0}", "ドライブの空き容量 {0}", "드라이브 여유 공간 {0}");
        AddFeatureCopy("storage.copies", "Duplicates ({0})", "重复录像 ({0})", "重複錄影 ({0})", "重複 ({0})", "중복 ({0})");
        AddFeatureCopy("storage.group", "Duplicate group {0}", "重复组 {0}", "重複群組 {0}", "重複グループ {0}", "중복 그룹 {0}");
        AddFeatureCopy("storage.scanning", "Checking copies…", "检查重复项…", "檢查重複項目…", "重複を確認中…", "중복 확인 중…");
        AddFeatureCopy("storage.paused", "Check paused", "检测已暂停", "檢查已暫停", "確認を一時停止中", "확인 일시 중지");
        AddFeatureCopy("storage.review", "Review duplicates", "查看重复录像", "檢視重複錄影", "重複を表示", "중복 파일 보기");
        AddFeatureCopy("storage.savings", "{0} groups of identical files · {1} in extra copies",
            "{0} 组内容相同的文件 · 额外副本占用 {1}", "{0} 組內容相同的檔案 · 額外副本占用 {1}",
            "同一ファイル {0} グループ · 余分なコピー {1}", "동일한 파일 그룹 {0}개 · 추가 복사본 {1}");
        AddFeatureCopy("storage.skipped", "Skipped {0} unreadable or changed files.", "已跳过 {0} 个无法读取或发生变化的文件。",
            "已略過 {0} 個無法讀取或有變更的檔案。", "読み取れないか変更された {0} ファイルを除外しました。", "읽을 수 없거나 변경된 파일 {0}개를 건너뛰었습니다.");
        AddFeatureCopy("storage.exact", "Only complete, byte-identical recordings are grouped. Review each group before removing files. Nothing is deleted automatically.",
            "只对内容完全相同的完整录像分组。请逐组确认需要保留的文件，应用不会自动删除。",
            "僅對內容完全相同的完整錄影分組。請逐組確認要保留的檔案，應用程式不會自動刪除。",
            "内容が一致する完了済みの録画をまとめます。残すファイルをグループごとに確認してください。自動削除は行いません。",
            "내용이 완전히 같은 녹화 파일만 묶습니다. 각 그룹에서 보관할 파일을 확인하세요. 자동으로 삭제하지 않습니다.");
    }
}
