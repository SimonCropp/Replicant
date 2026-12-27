// The headers of a request, which decide whether a stored response that has a Vary header can answer it.
// A copy, since sending a request changes its headers.
class RequestHeaders
{
    Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

    // The client is passed when the request is not yet sent, since only sending it adds the default headers
    public RequestHeaders(HttpRequestMessage request, HttpClient? client = null)
    {
        Add(request.Headers);
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (request.Content != null)
        {
            Add(request.Content.Headers);
        }

        if (client != null)
        {
            Add(client.DefaultRequestHeaders);
        }
    }

    // A header already added wins, as it does when HttpClient adds the default headers to a request.
    // A header on several lines means the same as one line with the values separated by commas.
    void Add(HttpHeaders headers)
    {
        foreach (var header in headers)
        {
            if (!values.ContainsKey(header.Key))
            {
                values.Add(header.Key, string.Join(", ", header.Value.Select(_ => _.Trim())));
            }
        }
    }

    // Names the variant of a response that this request selects. Any header can hold a secret, so this is
    // written to disk in place of the values. The key is hashed too, so that a value used with several
    // URIs does not give the same variant for each.
    // 64 bits is enough to tell apart the variants of one key, and keeps the path short, since
    // .NET Framework limits its length.
    public string GetVariant(CacheKey key, Vary vary)
    {
        using var stream = new MemoryStream();
        // Prefixes each string with its length, so no two combinations of headers give the same bytes
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(key.KeyHash);
        foreach (var name in vary.Names)
        {
            writer.Write(name);
            // A missing header only matches a missing header, not an empty one
            var found = values.TryGetValue(name, out var value);
            writer.Write(found);
            if (found)
            {
                writer.Write(value!);
            }
        }

        writer.Flush();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(stream.ToArray());
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }
}
