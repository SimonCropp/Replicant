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

    public void PurgeItem()
    {
        var tempContent = FileEx.GetTempFileName();
        var tempMeta = FileEx.GetTempFileName();
        var metaPath = Path.ChangeExtension(Content, "json");
        try
        {
            File.Move(Content, tempContent);
            File.Move(metaPath, tempMeta);
        }
        catch (Exception)
        {
            try
            {
                TryMoveTempFilesBack(Content, tempContent, tempMeta, metaPath);

               HttpCache.LogError($"Could not purge item due to locked file. Cached item remains. Path: {Content}");
            }
            catch (Exception e)
            {
                throw new($"Could not purge item due to locked file. Cached item is in a corrupted state. Path: {Content}", e);
            }
        }
        finally
        {
            File.Delete(tempContent);
            File.Delete(tempMeta);
        }
    }

    static void TryMoveTempFilesBack(string contentPath, string tempContent, string tempMeta, string metaPath)
    {
        if (File.Exists(tempContent))
        {
            File.Move(tempContent, contentPath, true);
        }

        if (File.Exists(tempMeta))
        {
            File.Move(tempMeta, metaPath, true);
        }
    }

    public static FilePair GetTemp()
    {
        var tempContent = FileEx.GetTempFileName();
        var tempMeta = FileEx.GetTempFileName();
        return new(tempContent, tempMeta);
    }
}