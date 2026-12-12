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
/// The endpoint claims the submission's key before calling the handler, so a handler is called at
/// most once for a key that it accepted. Return <see cref="PwaFormSubmissionResult.Invalid"/> or
/// <see cref="PwaFormSubmissionResult.Rejected"/>, or throw, and the key is released. Treat the
/// values as public input. A call is cancelled after 30 seconds.
/// </remarks>
public interface IPwaFormSubmissionHandler
{
    Task<PwaFormSubmissionResult> SubmitAsync(PwaFormSubmission submission, CancellationToken cancellationToken);
}
