namespace BaryoDev.Umbraco.Pwa.Models;

/// <summary>
/// A form submission replayed from a visitor's device, handed to
/// <see cref="Services.IPwaFormSubmissionHandler"/>.
/// </summary>
/// <remarks>
/// It carries the form id and the values and nothing that identifies a visitor: no address, no
/// user agent, no device id and no idempotency key.
/// </remarks>
public sealed class PwaFormSubmission
{
    public PwaFormSubmission(string formId, IReadOnlyDictionary<string, string[]> values)
    {
        FormId = formId ?? throw new ArgumentNullException(nameof(formId));
        Values = values ?? throw new ArgumentNullException(nameof(values));
    }

    /// <summary>The id of the form, one of the configured <c>FormSync:FormIds</c>.</summary>
    public string FormId { get; }

    /// <summary>
    /// The submitted values by field name. Public input: validate it as you would a posted form.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> Values { get; }
}

/// <summary>
/// What a handler decided about a submission. Made with <see cref="Accepted"/>,
/// <see cref="Invalid"/> or <see cref="Rejected"/>.
/// </summary>
public sealed class PwaFormSubmissionResult
{
    private PwaFormSubmissionResult(IReadOnlyDictionary<string, string[]>? errors, string? reason, bool accepted)
    {
        Errors = errors;
        Reason = reason;
        IsAccepted = accepted;
    }

    /// <summary>The submission was taken in.</summary>
    public static PwaFormSubmissionResult Accepted() => new(null, null, true);

    /// <summary>
    /// The values failed validation and nothing was saved. The visitor can fix them and submit
    /// again, and the attempt does not count as used. At most 100 fields and 10 messages per field
    /// are returned, and names and messages are cut to 300 characters.
    /// </summary>
    public static PwaFormSubmissionResult Invalid(IReadOnlyDictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new(errors, null, false);
    }

    /// <summary>
    /// The submission was refused for a reason that is not about one field. The reason is shown to
    /// the visitor and is cut to 300 characters.
    /// </summary>
    public static PwaFormSubmissionResult Rejected(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        return new(null, reason, false);
    }

    public bool IsAccepted { get; }

    public bool IsInvalid => Errors is not null;

    public bool IsRejected => Reason is not null;

    /// <summary>Field errors by field name. Null unless the result is invalid.</summary>
    public IReadOnlyDictionary<string, string[]>? Errors { get; }

    /// <summary>Null unless the result is rejected.</summary>
    public string? Reason { get; }
}
