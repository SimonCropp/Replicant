readonly struct Result :
    IDisposable
{
    readonly CacheEntry? entry;

    public FilePair? File => entry?.File;
    public HttpResponseMessage? Response { get; }
    public bool Revalidated { get; }
    public bool Stored { get; }
    public bool FromDisk { get; }

    public Result(CacheEntry entry, bool revalidated, bool stored)
    {
        this.entry = entry;
        Revalidated = revalidated;
        Stored = stored;
        FromDisk = true;
        Response = null;
    }

    public Result(HttpResponseMessage response)
    {
        entry = null;
        Response = response;
        Revalidated = true;
        Stored = false;
        FromDisk = false;
    }

    public async Task<Stream> AsStreamAsync(Cancel cancel)
    {
        if (Response == null)
        {
            return entry!.Content;
        }

        var stream = await Response.Content.ReadAsStreamAsync(cancel);
        return new StreamWithCleanup(stream, this);
    }

    public async Task<byte[]> AsBytesAsync(Cancel cancel)
    {
        if (Response == null)
        {
            var bytes = new byte[entry!.Content.Length];
            await entry.Content.ReadExactlyAsync(bytes, cancel);
            return bytes;
        }

        return await Response.Content.ReadAsByteArrayAsync(cancel);
    }

    public async Task<string> AsStringAsync(Cancel cancel)
    {
        if (Response == null)
        {
            using var reader = new StreamReader(entry!.Content);
            return await reader.ReadToEndAsync(cancel);
        }

        return await Response.Content.ReadAsStringAsync(cancel);
    }

    public async Task ToStreamAsync(Stream stream, Cancel cancel)
    {
        if (Response == null)
        {
            await entry!.Content.CopyToAsync(stream, cancel);
            return;
        }

        await Response.Content.CopyToAsync(stream, cancel);
    }

    public async Task ToFileAsync(string path, Cancel cancel)
    {
        using var stream = FileEx.OpenWrite(path);
        await ToStreamAsync(stream, cancel);
    }

    public Stream AsStream(Cancel cancel = default)
    {
        if (Response == null)
        {
            return entry!.Content;
        }

        var stream = Response.Content.ReadAsStream(cancel);
        return new StreamWithCleanup(stream, this);
    }

    public byte[] AsBytes(Cancel cancel = default)
    {
        if (Response == null)
        {
            var bytes = new byte[entry!.Content.Length];
            entry.Content.ReadExactly(bytes);
            return bytes;
        }

        var contentLength = Response.Content.Headers.ContentLength;
        using var stream = Response.Content.ReadAsStream(cancel);

        if (contentLength is <= int.MaxValue)
        {
            // Known length: read directly into correctly-sized array
            var length = (int)contentLength.Value;
            var buffer = new byte[length];
            stream.ReadExactly(buffer);
            return buffer;
        }

        // Unknown length: use MemoryStream
        using var memoryStream = new MemoryStream();
        stream.CopyTo(memoryStream);
        return memoryStream.ToArray();
    }

    public string AsString(Cancel cancel = default)
    {
        if (Response == null)
        {
            using var contentReader = new StreamReader(entry!.Content);
            return contentReader.ReadToEnd();
        }

        using var stream = Response.Content.ReadAsStream(cancel);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void ToStream(Stream stream, Cancel cancel = default)
    {
        if (Response != null)
        {
            Response.Content.CopyTo(stream, cancel);
            return;
        }

        entry!.Content.CopyTo(stream);
    }

    public void ToFile(string path, Cancel cancel = default)
    {
        using var stream = FileEx.OpenWrite(path);
        ToStream(stream, cancel);
    }

    // Owns the content, so it must be disposed instead of this
    public HttpResponseMessage AsResponseMessage() =>
        Response ?? entry!.ToResponse();

    public Task<HttpResponseMessage> AsResponseMessageAsync() =>
        Task.FromResult(AsResponseMessage());

    public void Dispose()
    {
        entry?.Dispose();
        Response?.Dispose();
    }
}