#nullable enable

namespace MMP.Herald.Templating;

/// <summary>
/// Controls whether a structured property appears in rendered message output.
///
/// Rendered properties appear inline in the message text when their name
/// matches a template placeholder. This is standard behavior.
///
/// Silent properties are carried through the pipeline - available to sinks,
/// signal handlers, JSON serializers, and structured queries - but are not
/// rendered into the human-readable message text. They appear in structured
/// output (JSON, context metadata) but not in console or plain text messages.
///
/// This solves the "structured data without message pollution" problem:
/// attach searchable metadata to events without cluttering the message.
///
/// Usage:
///   // Rendered: appears in "Order placed by Kaelen"
///   new LogProperty("customer", "Kaelen")
///
///   // Silent: carried as metadata, not shown in message text
///   new LogProperty("serverId", "us-east-3", Visibility: LogPropertyVisibility.Silent)
///   LogProperty.Silent("transactionId", "tx-9281")
/// </summary>
public sealed record LogPropertyVisibility(string Value)
{
    /// <summary>
    /// Property appears in rendered message output (default behavior).
    /// </summary>
    public static LogPropertyVisibility Rendered { get; } = new("Rendered");

    /// <summary>
    /// Property is carried through the pipeline but excluded from rendered
    /// message text. Still available in structured output, context metadata,
    /// signal payloads, and JSON serialization.
    /// </summary>
    public static LogPropertyVisibility Silent { get; } = new("Silent");

    /// <summary>
    /// Property carries PII (personally-identifiable information) or other
    /// sensitive data. Treated as <see cref="Silent"/> for rendering but
    /// also forces eager resolution to a string at the producer-thread
    /// boundary on async paths.
    ///
    /// <para>
    /// <c>FastPathAsyncSink</c> and the <c>LogEventFactory</c> finalisation
    /// scan call <c>.ToString()</c> on the value on the producer thread. This
    /// applies to every non-null value: a lazy
    /// <see cref="Func{T}"/> result and a value passed directly. The sink
    /// receives a string, so no <c>ToString()</c> of the value runs on the
    /// drain thread, where the ambient tenant is a different one. A null value
    /// stays null. If <c>ToString()</c> throws, the value is fallback text and
    /// the logging call does not fail. An event that the full queue drops has
    /// already paid for the <c>ToString()</c>. See the
    /// async-sink cross-tenant PII security posture
    /// (0.10.2 CHANGELOG entry) for the full threat model.
    /// </para>
    /// </summary>
    public static LogPropertyVisibility PiiSensitive { get; } = new("PiiSensitive");

    public override string ToString() => Value;
}
