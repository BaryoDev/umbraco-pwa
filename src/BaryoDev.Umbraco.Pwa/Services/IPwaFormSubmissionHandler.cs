using BaryoDev.Umbraco.Pwa.Models;

namespace BaryoDev.Umbraco.Pwa.Services;

/// <summary>
/// How a site takes in a form submission that was queued on a visitor's device and is now being
/// replayed.
/// </summary>
/// <remarks>
/// The package registers no handler. A site registers its own, for example
/// <c>builder.Services.AddScoped&lt;IPwaFormSubmissionHandler, MyHandler&gt;()</c>, and decides how
/// a submission enters its form system. Until one is registered the forms sync endpoint answers
/// 501 and claims nothing.
///
/// The endpoint claims the submission's key before calling the handler: at most once per key. The
/// key is released only when the handler returns <see cref="PwaFormSubmissionResult.Invalid"/> or
/// <see cref="PwaFormSubmissionResult.Rejected"/>, which say nothing was saved. A failure after the
/// claim is not retried with the same token: if the handler throws, returns null, takes longer than
/// 30 seconds (the request ends then, whether or not the handler honours its cancellation token) or
/// the client disconnects, the key stays claimed, the endpoint answers 502 and the visitor submits
/// again with a new token. Treat the values as public input.
/// </remarks>
public interface IPwaFormSubmissionHandler
{
    Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken);
}
