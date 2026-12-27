// A stored response that has been opened. It can be read to the end even if another request, or another
// process, purges or replaces it in the meantime.
class CacheEntry(FilePair file, Stream content, MetaData meta) :
    IDisposable
{
    public FilePair File { get; } = file;
    public Stream Content { get; } = content;
    public MetaData Meta { get; } = meta;

    // The response owns the content, so disposing it closes the file
    public HttpResponseMessage ToResponse()
    {
        var response = new HttpResponseMessage
        {
            Content = new StreamContent(Content)
        };
        Meta.ApplyToResponse(response);
        return response;
    }

    public void Dispose() =>
        Content.Dispose();
}
