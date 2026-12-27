[DebuggerDisplay("Content = {Content} | Meta = {Meta}")]
readonly struct FilePair(string content, string meta)
{
    public string Content { get; } = content;
    public string Meta { get; } = meta;

    public static FilePair FromContentFile(string path) =>
        new(path, Path.ChangeExtension(path, "json"));

    public bool Exists() =>
        File.Exists(Content) &&
        File.Exists(Meta);

    public static FilePair FromContentFile(FileInfo path) =>
        FromContentFile(path.FullName);

    // When the entry was stored. Not the content file's creation time, which Linux does not
    // reliably report, nor its last write time, which holds the expiry. The meta file is
    // written once when the entry is stored and never touched after.
    public DateTime GetStoredTime() =>
        File.GetLastWriteTimeUtc(Meta);

    // What the file system gives as the time of a file that does not exist
    public static bool IsMissing(DateTime storedTime) =>
        storedTime == FileEx.OldMinFileDate;

    // The content first, since that is what a lookup finds
    public void Delete()
    {
        File.Delete(Content);
        File.Delete(Meta);
    }

    public void SetExpiry(DateTimeOffset? expiry)
    {
        var lastWriteTimeUtc = ResolveWriteTime(expiry);
        File.SetLastWriteTimeUtc(Content, lastWriteTimeUtc);
    }

    static DateTime ResolveWriteTime(DateTimeOffset? expiry)
    {
        if (expiry == null)
        {
            return FileEx.MinFileDate;
        }

        var expiryDate = expiry.Value.UtcDateTime;

        if (expiryDate < FileEx.ExpiredFileDate)
        {
            return FileEx.ExpiredFileDate;
        }

        return expiryDate;
    }

    // Failing to remove an item must not fail the request that found or stored another. A copy that is left
    // behind is removed by a later lookup or store.
    public void PurgeItem()
    {
        try
        {
            Delete();
        }
        catch (Exception exception)
        {
            HttpCache.LogError($"Could not purge item. Path: {Content}. Error: {exception.Message}");
        }
    }

    public const string TempExtension = ".tmp";

    // In the cache directory, so that giving the files their final name never copies them to another drive, and
    // since Windows is slow when many threads move files between directories.
    // Nothing looks for the extension, so an entry is not found until it is complete.
    public static FilePair GetTemp(string directory)
    {
        var name = Path.Combine(directory, Path.GetRandomFileName());
        return new($"{name}.content{TempExtension}", $"{name}.meta{TempExtension}");
    }
}