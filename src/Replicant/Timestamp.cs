readonly struct Timestamp
{
    public DateTimeOffset? Expiry { get; }
    public DateTimeOffset Modified { get; }
    public Etag Etag { get; }
    public string UriHash { get; }
    public string Prefix { get; }
    public string ContentFileName { get; }
    public string MetaFileName { get; }

    public Timestamp(DateTimeOffset? expiry, DateTimeOffset modified, Etag etag, string uriHash)
    {
        Expiry = expiry;
        Modified = modified;
        Etag = etag;
        UriHash = uriHash;
        Prefix = $"{uriHash}_{modified:yyyy-MM-ddTHHmmss}_{etag.ForFile}.";
        ContentFileName = $"{Prefix}bin";
        MetaFileName = $"{Prefix}json";
    }

    public void ApplyHeadersToRequest(HttpRequestMessage request)
    {
        request.Headers.IfModifiedSince = Modified;
        request.AddIfNoneMatch(Etag);
    }

    public static Timestamp FromResponse(Uri uri, HttpResponseMessage response)
    {
        var now = DateTime.UtcNow;
        var hash = Hash.Compute(uri.AbsoluteUri);
        var etag = Etag.FromResponse(response);
        var expiry = response.GetExpiry(now);
        var modified = response.GetLastModified(now);
        return new(expiry, modified, etag, hash);
    }

    public Timestamp WithoutEtag() =>
        new(Expiry, Modified, Etag.Empty, UriHash);

    // Before ETags were escaped, a directory separator in one cut off the start of the file name, which left
    // {end of the etag}{guid}. No lookup finds such a file.
    public static bool IsCutOff(string path)
    {
        const int guidLength = 36;
        var file = Path.GetFileNameWithoutExtension(path);
        if (file.Length < guidLength ||
            !Guid.TryParseExact(file[^guidLength..], "D", out _))
        {
            return false;
        }

        // An entry stored while another copy was locked also ends with a guid, but has {hash}_{date}_ before it
        var indexOf = file.IndexOf('_');
        return indexOf < 0 ||
               file.Length < indexOf + 19 ||
               !TryParseModified(file.AsSpan(indexOf + 1, 17), out _);
    }

    static bool TryParseModified(CharSpan value, out DateTimeOffset modified) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-ddTHHmmss".AsSpan(), null, DateTimeStyles.AssumeUniversal, out modified);

    public static Timestamp FromPath(string path)
    {
        var file = Path.GetFileNameWithoutExtension(path);
        var fileSpan = file.AsSpan();
        var indexOf = fileSpan.IndexOf('_');

        // Expected format: {hash}_{yyyy-MM-ddTHHmmss}_{etag}
        // Minimum length after first underscore: 17 (date) + 1 (underscore) = 18
        if (indexOf < 0 || fileSpan.Length < indexOf + 19)
        {
            throw new ArgumentException(
                $"Invalid cache filename format. Expected '{{hash}}_{{yyyy-MM-ddTHHmmss}}_{{etag}}', got '{file}'",
                nameof(path));
        }

        var urlHashSpan = fileSpan[..indexOf];
        var modifiedSpan = fileSpan.Slice(indexOf + 1, 17);
        var etagSpan = fileSpan[(indexOf + 19)..];

        if (!TryParseModified(modifiedSpan, out var modified))
        {
            throw new ArgumentException(
                $"Invalid date format in cache filename. Expected 'yyyy-MM-ddTHHmmss', got '{modifiedSpan.ToString()}'",
                nameof(path));
        }

        var etag = Etag.FromFilePart(etagSpan.ToString());

        DateTime? expiry = File.GetLastWriteTimeUtc(path);
        if (FileEx.IsNoExpiry(expiry.Value))
        {
            expiry = null;
        }

        return new(expiry, modified, etag, urlHashSpan.ToString());
    }
}