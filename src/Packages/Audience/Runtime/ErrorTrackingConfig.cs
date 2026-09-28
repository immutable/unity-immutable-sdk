#nullable enable

namespace Immutable.Audience
{
    /// <summary>
    /// Exception-capture settings passed to <see cref="ImmutableAudience.Init"/>
    /// via <see cref="AudienceConfig.ErrorTracking"/>.
    /// </summary>
    public class ErrorTrackingConfig
    {
        /// <summary>
        /// Opts into sending C# exceptions logged through Unity (uncaught, or
        /// via <c>Debug.LogException</c>) as <c>exception_captured</c> events.
        /// Default <c>false</c>.
        /// </summary>
        /// <remarks>
        /// Captured only at <see cref="ConsentLevel.Full"/> consent, since the
        /// message and stack trace are free text. Managed exceptions only. Native crashes (segfaults, ANRs) are not
        /// covered. Each exception type is rate limited (burst, then a slow
        /// refill) so a repeating exception can't flood the event queue.
        /// </remarks>
        public bool CaptureExceptions { get; set; } = false;
    }
}
