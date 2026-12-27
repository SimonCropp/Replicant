// The stored response selected for a request
readonly struct CacheMatch(FilePair file, bool mustConfirm = false, bool canConfirm = true)
{
    public FilePair File { get; } = file;

    // True for "Vary: *", which must not be used until the server confirms it, neither because it is
    // fresh nor because of an error
    public bool MustConfirm { get; } = mustConfirm;

    // False when a 304 would not show that the response is the right one for this request, or for the next.
    // The request is then sent without conditional headers.
    public bool CanConfirm { get; } = canConfirm;
}
