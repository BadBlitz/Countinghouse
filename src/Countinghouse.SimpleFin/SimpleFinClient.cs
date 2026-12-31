using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Countinghouse.SimpleFin;

// Every network call to SimpleFIN goes through here. Nothing in this class touches the database
// or decrypts anything: it takes an already-decrypted access URL as a parameter so the caller
// controls how long the plaintext lives, and so this is testable against a stub handler.
public sealed class SimpleFinClient(HttpClient http)
{
    // How long to wait before each repeat of a request SimpleFIN isn't ready to answer. Few and
    // widening on purpose: the Bridge disables tokens that go far over 24 requests a day, and
    // doesn't say whether repeats count.
    internal static readonly int[] PollDelaysSeconds = [2, 5, 10, 15, 20, 30];

    // No repeat starts later than this after the first request. The Bridge may hold each request
    // for over a minute before answering, so counting repeats alone wouldn't bound the wait.
    internal static readonly TimeSpan MaxPollTime = TimeSpan.FromMinutes(4);

    // The Bridge has held a request for about 80 seconds before redirecting; giving up sooner
    // would turn a slow answer into a network failure.
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(100);

    // Replaced in tests so they don't wait.
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // The handler this client must run on. HttpClient's own redirect handling drops the
    // Authorization header, so a followed redirect arrives with no credentials and comes back as
    // a 403 that looks exactly like a revoked token. Redirects are followed in SendAsync instead.
    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    // Claims a setup token, returning the raw Access URL.
    //
    // This is single-use and destructive: the token is spent whether or not we manage to store
    // the result, and a second attempt returns 403. Callers must persist the return value before
    // doing anything else that can fail.
    public async Task<string> ClaimAccessUrlAsync(string setupToken, CancellationToken cancellationToken = default)
    {
        var claimUrl = DecodeSetupToken(setupToken);

        // The claim POST has no body; some servers still object to a missing Content-Length.
        var response = await SendAsync(
            uri => new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent("", Encoding.UTF8) },
            new Uri(claimUrl),
            "Couldn't reach the SimpleFIN Bridge to claim the token. The token has NOT been used — check the network and try again.",
            "The SimpleFIN Bridge didn't answer in time. Try the token again; if it's refused, it was used, so generate a new one.",
            cancellationToken);

        using (response)
        {
            var body = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new SimpleFinException(
                    "The Bridge rejected this setup token. Setup tokens can only be claimed once — generate a new one at bridge.simplefin.org and paste that instead.",
                    SimpleFinFailure.TokenAlreadyClaimed);
            }
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                throw new SimpleFinException(
                    "The Bridge reports payment required. Check the subscription at bridge.simplefin.org, then claim a fresh setup token.",
                    SimpleFinFailure.PaymentRequired);
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new SimpleFinException(
                    $"The Bridge returned {(int)response.StatusCode} when claiming the token.",
                    SimpleFinFailure.ServerError);
            }

            if (!SimpleFinAccessUrl.TryParse(body, out _, out var error))
            {
                throw new SimpleFinException(
                    $"The Bridge returned something that isn't a usable access URL ({error}) — the token may already be spent.",
                    SimpleFinFailure.InvalidResponse);
            }

            return body;
        }
    }

    // balancesOnly is what the mapping screen wants: it needs the remote account ids and names,
    // and pulling every transaction just to render a list of checkboxes is a lot of real
    // financial data to move around for nothing.
    public async Task<SimpleFinAccountSet> GetAccountsAsync(
        string accessUrl,
        DateOnly? startDate = null,
        bool includePending = true,
        bool balancesOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (!SimpleFinAccessUrl.TryParse(accessUrl, out var parsed, out var parseError))
        {
            throw new SimpleFinException(
                $"The stored access URL is unusable ({parseError}). Replace it with a new setup token.",
                SimpleFinFailure.AuthenticationFailed);
        }

        var query = new List<string>();
        if (startDate is { } start)
            query.Add($"start-date={ToUnixSeconds(start)}");
        if (includePending && !balancesOnly)
            query.Add("pending=1");
        if (balancesOnly)
            query.Add("balances-only=1");

        var uri = $"{parsed.BaseUrl}/accounts{(query.Count > 0 ? "?" + string.Join("&", query) : "")}";

        var response = await SendAsync(
            target =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, target);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", parsed.AuthorizationParameter);
                return request;
            },
            new Uri(uri),
            "Couldn't reach SimpleFIN. Nothing was changed locally.",
            "SimpleFIN didn't answer in time. Nothing was changed locally; try again later.",
            cancellationToken);

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                throw new SimpleFinException(
                    "SimpleFIN returned 402 Payment Required — the Bridge subscription has lapsed. Renew it at bridge.simplefin.org; no new token is needed.",
                    SimpleFinFailure.PaymentRequired);
            }
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                throw new SimpleFinException(
                    "SimpleFIN rejected the saved token" + await ServerReasonAsync(response, cancellationToken) +
                    ". Replace it with a new setup token.",
                    SimpleFinFailure.AuthenticationFailed);
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests)
            {
                // The Bridge allows 24 syncs per rolling 24 hours. Worth naming explicitly: it is
                // the one failure where the fix is to stop and wait rather than change anything,
                // and a bare "SimpleFIN returned 429" invites exactly the wrong response.
                throw new SimpleFinException(
                    "SimpleFIN's rate limit has been reached — it allows 24 syncs per rolling 24 hours. " +
                    "Nothing is wrong with the connection; wait a while and sync again.",
                    SimpleFinFailure.RateLimited);
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new SimpleFinException(
                    $"SimpleFIN returned {(int)response.StatusCode}.", SimpleFinFailure.ServerError);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                return JsonSerializer.Deserialize<SimpleFinAccountSet>(json, SimpleFinJson.Options)
                       ?? new SimpleFinAccountSet();
            }
            catch (JsonException ex)
            {
                // Deliberately not including the body: it holds real balances and payee names.
                throw new SimpleFinException(
                    "SimpleFIN returned a response that couldn't be parsed.", SimpleFinFailure.InvalidResponse, ex);
            }
        }
    }

    // Sends a request, following redirects by hand so the credentials survive them.
    //
    // While the Bridge is still collecting data from the banks it answers /accounts with a 307
    // back to the same URL and the message "Response not ready yet". That is a request to ask
    // again, so it's repeated with growing pauses until the answer is ready.
    private async Task<HttpResponseMessage> SendAsync(
        Func<Uri, HttpRequestMessage> createRequest, Uri uri,
        string unreachableMessage, string timeoutMessage, CancellationToken cancellationToken)
    {
        var target = uri;
        var started = Clock.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                using var request = createRequest(target);
                response = await http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new SimpleFinException(unreachableMessage, SimpleFinFailure.Network, ex);
            }
            // HttpClient reports its own timeout as a cancellation nobody asked for.
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SimpleFinException(timeoutMessage, SimpleFinFailure.Network, ex);
            }

            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } location)
            {
                return response;
            }

            response.Dispose();
            var next = new Uri(target, location);

            // The request carries credentials (or, for a claim, is one), so it only ever goes back
            // to the server it was addressed to.
            if (Uri.Compare(next, uri, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new SimpleFinException(
                    $"SimpleFIN redirected the request to a different server ({next.Host}), so it was stopped. " +
                    "Your token was not sent there.",
                    SimpleFinFailure.ServerError);
            }

            if (attempt >= PollDelaysSeconds.Length || Clock.GetElapsedTime(started) >= MaxPollTime)
            {
                throw new SimpleFinException(
                    "SimpleFIN is still collecting data from your banks and has nothing to send yet. Your token is fine " +
                    "and doesn't need replacing. Try again later; if this lasts for hours, the problem is at SimpleFIN.",
                    SimpleFinFailure.NotReady);
            }

            if (next == target)
                await Delay(TimeSpan.FromSeconds(PollDelaysSeconds[attempt]), cancellationToken);
            target = next;
        }
    }

    // What the server gave as the reason for refusing, as " (it said: ...)", or nothing. Only the
    // error list is read, and only from a refusal, so no account data can end up in a message.
    private static async Task<string> ServerReasonAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var errors = JsonSerializer.Deserialize<SimpleFinAccountSet>(json, SimpleFinJson.Options)?.Errors;
            return errors is { Count: > 0 } ? $" (it said: {string.Join("; ", errors)})" : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    // The setup token is Base64 of the claim URL and nothing else. Validating it here means a
    // mistyped paste fails before the single-use POST rather than after it.
    internal static string DecodeSetupToken(string setupToken)
    {
        if (string.IsNullOrWhiteSpace(setupToken))
            throw new SimpleFinException("Paste the setup token from bridge.simplefin.org first.", SimpleFinFailure.InvalidResponse);

        var trimmed = new string(setupToken.Where(c => !char.IsWhiteSpace(c)).ToArray());

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(trimmed));
        }
        catch (FormatException ex)
        {
            throw new SimpleFinException(
                "That doesn't look like a SimpleFIN setup token — it should be one long Base64 string with no spaces.",
                SimpleFinFailure.InvalidResponse, ex);
        }

        if (!Uri.TryCreate(decoded.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new SimpleFinException(
                "The setup token decoded to something that isn't a claim URL. Generate a new token at bridge.simplefin.org.",
                SimpleFinFailure.InvalidResponse);
        }

        return uri.ToString();
    }

    // start-date is "on or after", and the protocol counts in whole seconds from the epoch.
    //
    // Midnight UTC of the requested day. The server filters on `posted`, which comes back
    // normalized to midday UTC, so this cleanly includes everything posted that day onward. Note
    // it is deliberately a touch wider than needed: rows are selected by `posted` but dated by
    // `transacted_at`, which is earlier, and erring wide is safe because each account discards
    // what it already has.
    internal static long ToUnixSeconds(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
}
