static class DeriveCacheStatus
{
    public static CacheStatus GetCacheStatus(this HttpResponseMessage response, bool staleIfError, bool cache404, bool throwOnError = true)
    {
        // Checked before no-store and no-cache: a 304 confirms the cached content, it does not replace it
        if (response.IsNotModified())
        {
            return CacheStatus.Hit;
        }

        // Checked before no-store and no-cache: an error response must not be stored as content,
        // and staleIfError applies whatever cache directives the error response carries
        if (!response.IsSuccessStatusCode &&
            (!cache404 || response.StatusCode != HttpStatusCode.NotFound))
        {
            if (staleIfError)
            {
                return CacheStatus.UseStaleDueToError;
            }

            if (!throwOnError)
            {
                return CacheStatus.Error;
            }

            response.EnsureSuccess();
        }

        if (response.IsNotStorable())
        {
            return CacheStatus.NoStore;
        }

        if (response.IsNoCache())
        {
            return CacheStatus.Revalidate;
        }

        return CacheStatus.Stored;
    }
}