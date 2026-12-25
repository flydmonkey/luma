using System.Runtime.InteropServices;

namespace Luma.Core.Library;

// The Shell callback interface and its containing type must both be public for COM visibility.
public static class RecycleBin
{
    private const uint RecycleOnDelete = 0x00080000; // FOFX_RECYCLEONDELETE
    private const uint EarlyFailure = 0x00100000; // FOFX_EARLYFAILURE requires FOF_NOERRORUI
    private const uint NoErrorUi = 0x0400;
    private const uint Silent = 0x0004;
    private const uint NoConfirmation = 0x0010;
    private const uint NoConnectedElements = 0x2000;
    private const uint RecycleTransfer = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
    private const int Abort = unchecked((int)0x80004004); // E_ABORT

    internal static void Move(string path, MediaFingerprint? version = null)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType != DriveType.Fixed ||
            (File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("This file cannot be moved to the Recycle Bin.");

        // HTTP handlers run in the MTA. All Shell COM objects must stay on the same STA.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                MoveOnSta(fullPath, version);
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Luma Recycle Bin" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        completion.Task.GetAwaiter().GetResult();
    }

    private static void MoveOnSta(string path, MediaFingerprint? version)
    {
        var shellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        var operationClass = Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), true)!;
        var operation = (IFileOperation)Activator.CreateInstance(operationClass)!;
        nint item = 0;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, ref shellItem, out item));
            operation.SetOperationFlags(RecycleOnDelete | EarlyFailure | NoErrorUi | Silent | NoConfirmation | NoConnectedElements);
            var guard = new RecycleGuard(path, version);
            operation.DeleteItem(item, guard);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            if (aborted != 0 || !guard.Recycled || File.Exists(path))
                throw new IOException("Windows could not move the file to the Recycle Bin.");
        }
        finally
        {
            if (item != 0) Marshal.Release(item);
            Marshal.FinalReleaseComObject(operation);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out nint item);

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage(nint message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem(nint item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(nint item, nint name, nint sink);
        void RenameItems(nint items, nint name);
        void MoveItem(nint item, nint folder, nint name, nint sink);
        void MoveItems(nint items, nint folder);
        void CopyItem(nint item, nint folder, nint name, nint sink);
        void CopyItems(nint items, nint folder);
        void DeleteItem(nint item, IFileOperationProgressSink sink);
        void DeleteItems(nint items);
        void NewItem(nint folder, uint attributes, nint name, nint template, nint sink);
        void PerformOperations();
        void GetAnyOperationsAborted(out int aborted);
    }

    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int hr, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int hr, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int hr, nint created);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int hr, nint created);
        [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int hr, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class RecycleGuard(string? path = null, MediaFingerprint? version = null) : IFileOperationProgressSink
    {
        public bool Recycled { get; private set; }
        // If the Shell offers a permanent deletion instead, fail this operation before it runs.
        public int PreDeleteItem(uint flags, nint item)
        {
            if ((flags & RecycleTransfer) == 0) return Abort;
            // The Shell can take time to prepare the operation after the confirmation check.
            if (version is not null && (path is null || MediaFingerprint.TryCapture(path) != version)) return Abort;
            return 0;
        }
        public int PostDeleteItem(uint flags, nint item, int hr, nint created)
        {
            // The Shell can report COPYENGINE_S_DONT_PROCESS_CHILDREN (0x00270008)
            // after a successful move. Require both a successful HRESULT and a recycled item.
            Recycled = hr >= 0 && created != 0 && (flags & RecycleTransfer) != 0;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint flags, nint item, nint name) => Abort;
        public int PostRenameItem(uint flags, nint item, nint name, int hr, nint created) => 0;
        public int PreMoveItem(uint flags, nint item, nint folder, nint name) => Abort;
        public int PostMoveItem(uint flags, nint item, nint folder, nint name, int hr, nint created) => 0;
        public int PreCopyItem(uint flags, nint item, nint folder, nint name) => Abort;
        public int PostCopyItem(uint flags, nint item, nint folder, nint name, int hr, nint created) => 0;
        public int PreNewItem(uint flags, nint folder, nint name) => Abort;
        public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int hr, nint created) => 0;
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }
}
