static class FileEx
{
    //Seems windows or .net behaviour has changed and using FromFileTimeUtc(0) is now ignored
    public static DateTime OldMinFileDate { get; } = DateTime.FromFileTimeUtc(0);
    // Written as the expiry of an entry that has no expiry information
    public static DateTime MinFileDate { get; }  = DateTime.FromFileTimeUtc(1);

    // A file system does not hand back exactly what was set. Linux and macOS store times relative
    // to 1970, so the 1601 marker can come back shifted or clamped to the epoch. No real expiry
    // is before 1970, so anything up to a day after it is the marker.
    static DateTime noExpiryLimit = new(1970, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    public static bool IsNoExpiry(DateTime lastWriteTimeUtc) =>
        lastWriteTimeUtc < noExpiryLimit;

    // Written as the expiry of an entry that is already expired but whose expiry can't be stored as a file time,
    // e.g. no-cache, an invalid Expires such as "-1", or an Expires before 1970. The earliest time IsNoExpiry
    // does not treat as the no expiry marker, so it is kept distinct from MinFileDate, and it round trips on
    // Linux and macOS.
    public static DateTime ExpiredFileDate { get; } = noExpiryLimit;

    public static string TempPath { get; } = Path.GetTempPath();

    public static Encoding Default(this Encoding? encoding) =>
        encoding ?? Encoding.UTF8;

    // Shares everything, so that a stored response that is being read can still be removed. Sharing write is
    // for .NET Framework, which opens a file for writing to set its last write time.
    public static Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, true);

    public static string GetTempFileName(string? extension = null)
    {
        var randomFileName = Path.GetRandomFileName();
        if (extension != null)
        {
            randomFileName = $"{randomFileName}.{extension}";
        }

        return Path.Combine(TempPath, randomFileName);
    }

    // The limits on a path and a file name depend on the file system and, on .NET Framework, on the configuration
    // of the app. So ask the file system, except for a path that is within all of them.
    public static bool IsTooLong(string path)
    {
        if (Encoding.UTF8.GetByteCount(path) <= 255)
        {
            return false;
        }

        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception exception)
            when (exception is FileNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            // Depending on the platform: path too long, directory not found, or invalid name
            return true;
        }
    }

    public static Stream OpenWrite(string path) =>
        new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
}