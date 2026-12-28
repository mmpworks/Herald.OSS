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
/// The {Properties} token of an output template does show them.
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
    /// sensitive data. Treated as <see cref="Silent"/> for message text, and
    /// also left out of the {Properties} token of an output template. Structured
    /// output still carries the value. The value becomes a string on the
    /// producer thread, before an async path queues the event.
    ///
    /// <para>
    /// The event factories, <c>Log(LogEvent)</c>, <c>PipelineBridge.Log</c> to a
    /// Herald logger, and <c>FastPathAsyncSink</c> call <c>.ToString()</c> on the
    /// value on the producer thread. This applies to a lazy
    /// <see cref="Func{T}"/> result, to a value passed directly, and to a value
    /// that an enricher puts on the property. The property then holds a string,
    /// made while the caller's ambient state was in effect. A string stays the
    /// same instance, and a null value stays null. If <c>ToString()</c> throws,
    /// the value is fallback text and the logging call does not fail. An event that the full queue drops has
    /// already paid for the <c>ToString()</c>. See the
    /// async-sink cross-tenant PII security posture
    /// (0.10.2 CHANGELOG entry) for the full threat model.
    /// </para>
    ///
    /// <para>
    /// Limit: pass the property as a <see cref="LogProperty"/>. One that is cast
    /// to <c>object</c> and passed as a message argument is put inside a new
    /// property without this tag, so nothing on this page applies to it.
    /// </para>
    /// </summary>
    public static LogPropertyVisibility PiiSensitive { get; } = new("PiiSensitive");

    public override string ToString() => Value;
}
