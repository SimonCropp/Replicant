// The stored response selected for a request
readonly struct CacheMatch(CacheEntry entry, bool mustConfirm = false, bool canConfirm = true)
{
    public CacheEntry Entry { get; } = entry;

    // Both are read from the files, so they are read now, while the files are known to be those of the entry
    public Timestamp Timestamp { get; } = Timestamp.FromPath(entry.File.Content);
    public DateTime Stored { get; } = entry.File.GetStoredTime();

    // True for "Vary: *", which must not be used until the server confirms it, neither because it is
    // fresh nor because of an error
    public bool MustConfirm { get; } = mustConfirm;

    // False when a 304 would not show that the response is the right one for this request, or for the next.
    // The request is then sent without conditional headers.
    public bool CanConfirm { get; } = canConfirm;
}
