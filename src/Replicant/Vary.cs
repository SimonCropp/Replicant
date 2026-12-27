// The request headers that a response varies on, taken from its Vary header
// https://www.rfc-editor.org/rfc/rfc9111#section-4.1
readonly struct Vary
{
    static string headerName = "Vary";

    // Lower case, distinct and sorted, so the same headers written differently give the same variant
    public string[] Names { get; }

    public bool IsEmpty => Names.Length == 0;

    // "Vary: *" means that more than the request headers decided the response, so it never matches a request
    public bool IsAny => Names.Contains("*");

    Vary(IEnumerable<string> values) =>
        Names = values
            .SelectMany(_ => _.Split(','))
            .Select(_ => _.Trim().ToLowerInvariant())
            .Where(_ => _.Length > 0)
            .Distinct()
            .OrderBy(_ => _, StringComparer.Ordinal)
            .ToArray();

    public static Vary FromResponse(HttpResponseMessage response) =>
        response.Headers.TryGetValues(headerName, out var values) ? new(values) : new([]);

    // The headers are null when the metadata is an empty object
    // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
    public static Vary FromMeta(MetaData meta) =>
        new((meta.ResponseHeaders ?? [])
            .Where(_ => _.Key.Equals(headerName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(_ => _.Value));
}
