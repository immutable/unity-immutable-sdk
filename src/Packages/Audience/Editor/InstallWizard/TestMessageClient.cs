#nullable enable

using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Immutable.Audience.Editor
{
    /// <summary>
    /// Posts the wizard's one test message and turns the reply into something the window can show.
    /// It never touches Unity, so it is safe to await off the main thread.
    /// </summary>
    internal static class TestMessageClient
    {
        private const int TimeoutSeconds = 15;
        private const int MaxReplyBytes = 100_000;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };

        internal static async Task<ServerAnswer> PostAsync(string url, string key, string payload)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Headers.Add(Constants.PublishableKeyHeader, key);
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                    // Headers only first, so a reply is never buffered whole before it is size-checked.
                    using (var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        var body = await ReadCappedAsync(response.Content).ConfigureAwait(false);
                        return InstallWizardLogic.Interpret((int)response.StatusCode, body);
                    }
                }
            }
            catch (TaskCanceledException)
            {
                return InstallWizardLogic.Unreachable(url, $"No answer after {TimeoutSeconds} seconds.");
            }
            catch (Exception ex)
            {
                return InstallWizardLogic.Unreachable(url, ex.GetBaseException().Message);
            }
        }

        // Null when the reply is bigger than a real one, which then reads as not the Audience server.
        private static async Task<string?> ReadCappedAsync(HttpContent content)
        {
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                var buffer = new byte[MaxReplyBytes + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer, total, buffer.Length - total).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                }

                return total > MaxReplyBytes ? null : Encoding.UTF8.GetString(buffer, 0, total);
            }
        }
    }
}
