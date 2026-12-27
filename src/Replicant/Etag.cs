readonly struct Etag
{
    public bool IsEmpty { get; }

    public string ForWeb
    {
        get
        {
            ThrowIfEmpty();
            return field;
        }
    }

    public string ForFile { get; }

    internal static Etag Empty { get; } = new(string.Empty, string.Empty, true);

    internal Etag(string forWeb, string forFile, bool isEmpty)
    {
        ForWeb = forWeb;
        IsEmpty = isEmpty;
        ForFile = forFile;
    }

    // What the file part starts with when the rest is the whole header, percent encoded.
    // The other file parts are S or W then the tag as is, or empty when there is no ETag.
    const char escaped = 'E';

    static char[] invalidFileNameChars = Path.GetInvalidFileNameChars();

    public static Etag FromFilePart(string value)
    {
        if (value == string.Empty)
        {
            return Empty;
        }

        var tag = value[1..];
        if (value[0] == escaped)
        {
            return new(Uri.UnescapeDataString(tag), value, false);
        }

        if (value.StartsWith('W'))
        {
            return new($"W/\"{tag}\"", value, false);
        }

        return new($"\"{tag}\"", value, false);
    }

    public static Etag FromResponse(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("ETag", out var values))
        {
            return Empty;
        }

        var tag = values.First();

        return FromHeader(tag);
    }

    public static Etag FromHeader(string? tag)
    {
        if (tag == null)
        {
            return Empty;
        }

        return new(tag, GetFilePart(tag), false);
    }

    static string GetFilePart(string tag)
    {
        var part = tag.StartsWith("W/") ? $"W{tag[2..].Trim('"')}" : $"S{tag.Trim('"')}";

        // Only escape when the file system requires it, so the name of an entry that is already stored does not change
        if (part.IndexOfAny(invalidFileNameChars) == -1)
        {
            return part;
        }

        return $"{escaped}{Uri.EscapeDataString(tag)}";
    }

    void ThrowIfEmpty()
    {
        if (IsEmpty)
        {
            throw new("Cant use on empty Etag.");
        }
    }
}