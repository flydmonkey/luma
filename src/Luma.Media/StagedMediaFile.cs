using Luma.Core.Library;

namespace Luma.Media;

// Keep unfinished media out of the library and on the destination volume, so publishing
// is a single rename. Only explicit replace operations may overwrite an existing file.
internal sealed class StagedMediaFile : IDisposable
{
    private readonly string _destination;
    public string TemporaryPath { get; }

    public StagedMediaFile(string destination)
    {
        _destination = destination;
        var folder = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        LibraryPaths.EnsureMetaFolder(folder);
        TemporaryPath = Path.Combine(LibraryPaths.MetaFolder(folder), $"{Guid.NewGuid():N}.tmp{Path.GetExtension(destination)}");
    }

    public string Publish(bool replace, MediaFingerprint? expected = null)
    {
        if (replace)
        {
            ArgumentNullException.ThrowIfNull(expected);
            expected.Verify(_destination);
            // Keep the file actually displaced by the atomic replace until we have checked its identity.
            // This also covers another process swapping the name after the check above.
            var backup = TemporaryPath + ".previous";
            File.Replace(TemporaryPath, _destination, backup);
            try { expected.Verify(backup); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep both versions if the destination changes yet again or rollback fails.
                var recovery = backup + ".displaced";
                try { File.Replace(backup, _destination, recovery); }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Cannot restore the original file. Check {backup}.", restore);
                }
                throw new IOException($"The source changed while saving. Check {recovery}.", ex);
            }
            try { File.Delete(backup); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return _destination;
        }

        try
        {
            File.Move(TemporaryPath, _destination);
            return _destination;
        }
        catch (IOException) when (File.Exists(_destination))
        {
            // Another export or an external writer may have claimed this name during conversion.
            var folder = Path.GetDirectoryName(_destination) ?? "";
            var alternate = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(_destination)}-{Guid.NewGuid():N}{Path.GetExtension(_destination)}");
            File.Move(TemporaryPath, alternate);
            return alternate;
        }
    }

    public void Dispose()
    {
        try { File.Delete(TemporaryPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
