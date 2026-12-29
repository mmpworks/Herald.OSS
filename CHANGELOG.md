# Changelog

All notable changes to Herald.OSS are documented here. The format is
based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
this project adheres to [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.15.0] — 2026-12-28

### Breaking

- **The typed `StructuredLogger` overloads have a new signature. Recompile
  every assembly that calls them.** This covers `Verbose`, `Debug`,
  `Information`, `Warning` and `Error` with 1 to 16 values, with and without a
  `LogCategory`. Each overload has one new optional parameter,
  `NameParameterGuard nameGuard`, between the values and the name parameters.
  - Who is affected: an assembly compiled against an earlier version that runs
    against this one without a rebuild. This includes a library you reference
    that calls these methods. The symptom is a `MissingMethodException` when
    a method that makes a typed call runs.
  - What to do: rebuild the assembly. For a library, use a build made against
    this version.
  - Binds to a different overload with no error, on every C# version: a
    dictionary followed by an untyped `null` in the form with a category, such
    as `Information(LogCategory.App, "t", dictionary, null)`. Earlier versions
    logged the dictionary as a property. The call now binds to the overload
    with `context` and `properties`, so the dictionary becomes the event
    context and the event has no properties. To log the dictionary as a
    property, remove the `null` or write `arg1: dictionary` without it.
  - Compile errors. These call forms compiled before on at least one C#
    version:
    1. Explicit type arguments with a name passed by position, such as
       `Information<string>("{A}", "a", "UserId")`. Write `name1: "UserId"`.
    2. A 17th value that is a string, after 16 values. C# 13 and later used it
       as a property name. C# 12 already gave error CS0121 when the values
       before it were also strings. Log 16 values or fewer.
    3. A method group converted to a delegate that lists the name parameters.
       Use a lambda.
    4. A typed call with a trailing string inside an expression tree
       (`Expression<Action>`), compiled with C# 12. The error is CS0854, as on
       C# 13 and later. Use a delegate.
  - Not affected: other calls that pass typed values, and named arguments such
    as `name1: "UserId"`.

### Added

- **A `null` without a type is logged as a value.** `StructuredLogger` has one
  more overload for each typed overload, with `object?` values. An untyped
  `null` and a `dynamic` value that is null at run time bind to it, except
  after a `LogCategory` in the calls listed under "Not covered".
  `Information("{A} {B}", "a", null)` logs `a null`. Earlier versions logged
  `a {B}` and lost the value. A null in another position gave a compile error
  or a `RuntimeBinderException`.
  - Size: 160 more public methods. With all the typed-call changes listed here,
    `Herald.OSS.dll` grows by 122,880 bytes: from 2,158,592 to 2,281,472 bytes
    for net8.0, and from 2,214,912 to 2,337,792 bytes for net10.0. All four are
    Release builds with SDK 10.0.405 and `ContinuousIntegrationBuild=true`.
  - When the compiler selects it: on C# 13 and later, only when no other
    overload applies. On C# 12, also when every value has the static type
    `object`.
  - Allocation: none for reference values. A value type is boxed. The call
    `(1, null)` allocates 24 bytes.
  - Interceptors: a call with a literal template is intercepted, as a typed
    call is. A call with a `dynamic` argument is not, because its overload is
    chosen at run time. A call with an explicit name is not.
  - Not covered: after a `LogCategory`, the overload with `context` and
    `properties` takes the call when all of these are true:
    1. Value 1 is an untyped `null` or `default`.
    2. Value 2, if present, is an untyped `null` or `default`.
    3. Values 3 and 4, if present, are strings, `null` or `default`.
    4. Value 5, if present, converts to `int`.

    An example is `Information(LogCategory.App, "{A} {B}", null, null)`. The
    event then has no values, and there is no warning. A `dynamic` value that is
    null counts as `null`. A call with six or more values is logged, apart from
    the untyped `default` values described under "Known gap" below.

    Two or more values that are all an untyped `default` bind to the overload
    that takes `LogProperty` values instead. The message is then
    `[Template error: ArgumentNullException]` and the template. A .NET 8 build
    does this since 0.14.2, which added that overload for .NET 8.

    These calls did the same in earlier versions. To log the values, name them:
    `arg1: null, arg2: null`. The other way is to give the first value and every
    `default` a type: `(string?)null, default(string)`. A type on the first
    value alone is not enough when an untyped `default` follows it.

### Fixed

- **Closing the logger now waits for sinks that send in the background.** In
  0.14.2 and earlier, a program that closed the logger and exited at once lost
  the last group of lines from the HTTP sink and any other sink with only an
  async close. Herald wraps each sink, and the wrapper did not pass that close
  on. The close now goes through the level filter and the metrics wrapper too,
  so a file sink with its own minimum level also closes.
- **A sink that never finishes cannot hang the close.** Herald waits 10 seconds
  for such sinks, side by side, and reports a time-out to the failure sink.
- **After a hot reload, the final close reaches the live pipeline.** Before, it
  closed the old pipeline again and left the new one open. Old async sinks now
  close after a reload, so a custom provider must return a new sink for each
  `CreateSink` call. Pinned by `AsyncSinkCloseThroughWrappersTests`.
- **A trailing string value is no longer lost when the caller compiles with
  C# 12.** C# 12 is the default for a .NET 8 project. `Information("{A} {B}",
  "a", "b")` bound to the one-value overload, and `"b"` became the property
  name of `"a"`. The log line read `a {B}`, and the compiler gave no warning.
  Longer calls could lose two values: `Information("{A} {B} {C} {D}", 1, "b",
  "c", "d")` logged `1 b {C} {D}`. Three values with a trailing string could
  give error CS0121 instead, for example `(1, 2, "c")`. **Logs written by an
  assembly compiled with C# 12 may miss data.** C# 12 ignores
  `[OverloadResolutionPriority]`, which selects the overload on C# 13 and
  later. The new guard parameter accepts no string, so a call whose values all
  have a type binds to the overload that takes every value on each C# version.
  The attribute stays. The typed Serilog-compat overloads have no name
  parameters and are unchanged. Pinned by `TypedArgsCSharp12BindingTests`.
  Known gap: an untyped `default` or `new()` after the first value can convert
  to the guard. That value is lost with no warning, and so is each `null` or
  string after it. `Information("{A} {B} {C}", "a", default, "c")` logs only
  `a`. For one `default` after typed values this is the earlier behaviour. The
  other forms gave a compile error before, for example `("a", new())`,
  `(null, default)`, `(default, default)`, `(null, new())` and
  `("a", default, "c")`. Write the type, such as `default(string)`, or name the
  values.
- **A trailing `dynamic` string is no longer lost.** This affected every C#
  version, because the run-time binder ignores `[OverloadResolutionPriority]`.
  `Information("{A} {B}", 1, text)` with a `dynamic` string `text` logged
  `1 {B}`. With three values it threw `RuntimeBinderException`, and with four it
  could lose two values. Every value is now logged.
- **A template used with two different numbers of values no longer throws.**
  `Information(template, "one")` followed by `Information(template, "one",
  "two")` with the same template threw `IndexOutOfRangeException`. The cache of
  property names had one entry per naming policy and template, and the second
  call read the one name of the first call. The number of values is now part of
  the key. A cached call still does one lookup and allocates nothing. The first
  call of a template that is not intercepted allocates 8 bytes more, once. A
  template takes one of the 8,192 cache entries for each number of values.
  `NameResolverCache.TryGetCached` has a new overload with the number of
  values. The earlier overload stays and returns the entry with the most values.
- **The interceptor no longer ignores a property name passed by position.** A
  call with an argument after the values now stays on the run-time path, which
  uses the name. A call with `name1:` already did.
- **The interceptor names each value after its own parameter.** With named
  arguments out of order, such as `arg2: city, arg1: user`, a template without
  holes logged the two names swapped. A custom naming policy received `arg1`
  instead of the argument text. A call with one `dynamic` value no longer gets
  an interceptor.

## [0.14.2] — 2026-12-28

### Security

- **`Destructure<T>` and `WithDestructuringPolicy` now hide the same parts on
  every output.** In 0.14.1 and earlier, a rule such as
  `Destructure<Customer>(c => new { c.Name })` with `{@Customer}` could still
  print the whole object. The normal fast route ignored the rule. The console
  ignored it on every route. The property values in JSON output, and in sinks that
  read properties, also held the original object. Herald now applies the rule
  where the value enters the logger, so nothing behind that point sees the
  object. A rule that throws prints a notice in place of the object. **Action if
  you use these rules to hide data:** upgrade, then check stored logs for values
  the rules should have hidden. A rule still covers only values logged with
  `{@Name}` or `LogPropertyCaptureMode.Destructure`. It does not cover
  `{Name}`, values in a `ForContext` or scope dictionary, or events injected
  through `Log(LogEvent)`.
- **A value tagged `LogPropertyVisibility.PiiSensitive` now stays out of message
  text.** In 0.14.1 and earlier, the console, text files and the live log view
  printed it, although the documentation says they do not. On async routes, its
  `ToString` could also run on another thread, outside the caller's tenant. The
  entries under "Fixed" list each route. **Action if you use this tag:** upgrade,
  then check stored text logs. JSON and OTLP output still
  carry the value, as documented.

### Changed

- **The flight recorder adds no memory per line.** The slots are reserved once,
  when the logger is built: 200 by default, changed with
  `WithFlightRecorder(bufferSize: …)`. On .NET 10 in this test environment:

  | Line | 0.14.1 | 0.14.2 |
  |---|---:|---:|
  | Held, 1 value | 580 ns, 640 B | 105 to 140 ns, 0 B |
  | Written, 2 values, recorder on | 662 ns, 744 B | 75 to 100 ns, 0 B |

  A logger with 200 slots reserves approximately 120 KB at the start.
- Lines that carry an object, a scope or a tenant still build a full event. That
  keeps destructuring rules, scope values and the tenant on replayed lines.
- A pipeline with enrichers, custom decorators, async logging, batching or
  filters also builds full events, as before.
- **Dispose of a `WithFastAsyncSink` pipeline is a shutdown with a defined
  contract.** An event logged while the queue drains is dropped and counted. An
  event logged after dispose reaches the sinks on the caller's thread only when
  every queue drained, and an audit sink failure there throws to the caller.
  After a drain that timed out, later events are dropped and the first one
  writes one line to the failure sink. `AsyncResource.DisposeAsync()` is not a
  flush: the queue stays closed. The five-second limit covers the drain only, so
  a sink whose own `Dispose` blocks is outside it. The first dispose of a used
  queue writes one line with the events queued, delivered, failed, dropped by a
  full queue, dropped during the drain and abandoned at the time-out. The line
  goes to the failure sink when events were lost, and to `HeraldRuntimeMessages`
  as an `Info` notice when none were. Pinned by `FastAsyncSinkDisposalReportTests`.

- **On the async route, the inner kernel sink now receives typed-call properties
  in `LogEventBuffer.CompactProperties`, as on the sync route.** Before, it
  received them in `Properties`.
  - Who is affected: an `IKernelSink` that reads only `buffer.Properties`.
  - Symptom: zero properties and no error.
  - What to do: read the span that is not empty, or call `buffer.ToLogEvent()`.
    A sink that derives from `HeraldSinkBase` and keeps the default
    implementation needs no change.
- **JSON output on the async route now matches the sync route.** This applies
  to each property of a typed call, strings included.
  - `JsonFormatter` (the JSON file sink) writes `"count":{"value":"5"}`. Before,
    it wrote `"count":{"value":"5","capture_mode":"Default"}`. The
    `capture_mode` field is no longer written, also for `Destructure` and
    `Stringify`.
  - `Utf8JsonFormatter`, when a sink gives it the buffer, writes a number as a
    number (`"value":42`). Before, it wrote a quoted string with a
    `capture_mode` field.
  - Who is affected: a log query that reads `capture_mode` from JSON written
    behind `WithFastAsyncSink`. The query matches nothing and gives no error.

- **An enricher now sees resolved values.** It gets a string for a
  `PiiSensitive` value and the factory result for a lazy value. Before, it got
  the original object and the factory. A copy that an enricher adds under a new
  name has no visibility tag.

### Known limits

- **The exported JSON configuration holds a `WithFastEnrichment` value as plain
  text, without its visibility tag.** This includes a `PiiSensitive` value.
  Protect the output of `ExportConfigJson` as you protect the value.

### Fixed

- **A value whose `ToString` throws no longer loses its line.** On the normal
  route the whole line disappeared from the console and from files. The line now
  shows a notice in place of that value. A broken template or number format keeps
  its line too.
- **A `LogProperty` in a typed call keeps its tag.** In
  `Information(category, "{Card} {Count}", cardProperty, 5)`, Herald used the whole
  property as the value. The text form of a property shows its value, so a tagged
  value could appear in message text. On .NET 8 this also happened when every
  argument was a `LogProperty`. `InformationI($"…")`, `LogCompact` and an argument cast to
  `object` had the same defect. The property now keeps its own name, value and tag.
  A call with such an argument builds full properties. Other calls do not change.
  - `Information(category, $"{cardProperty}")` is not covered. C# builds that text
    before Herald gets it. Use `InformationI` for an interpolated message.
- **A `PiiSensitive` value no longer appears in message text.** The message
  renderer, the console output and the live log view leave it out, as they do
  for `Silent`. Structured output (JSON, OTLP) still carries the value.
  `LogProperty.IsSilent` is now true for both.
- **A hole with a capture mode or a format keeps the visibility tag.** For
  `{@x}`, `{$x}` and `{x:N2}`, the console and the live log view now leave out a
  `Silent` or `PiiSensitive` value, as they do for `{x}`. Before, they printed
  it on a pipeline that does not use the kernel path. Structured output still
  carries the value.
- **The `{Properties}` token of an output template leaves out a `PiiSensitive`
  property.** Before, a text file sink with such a template wrote its name and
  value. A `Silent` property still shows in `{Properties}`, as before.
- **A static property from `WithFastEnrichment` keeps its visibility tag on
  every call form.** A typed-argument, interpolated or `LogCompact` call removed
  the tag. A `Silent` or `PiiSensitive` value then showed in message text, the
  live log view and `{Properties}`, and with `WithFastAsyncSink` an object ran its
  `ToString` on the drain thread.
  - Who is affected: a logger with at least one tagged static property. Those
    calls now build full properties, which allocates more for each event, and a
    kernel sink gets them in `Properties` and not in `CompactProperties`. A lazy
    static value on such a logger now runs for each event on those calls, as it
    does on a call with a property list.
  - A logger with no tagged static property is not affected.
- **An enricher that replaces a property keeps the visibility tag.**
  `UpsertProperty`, and `AddOrUpdateProperty` in a Serilog enricher, removed the
  tag. A `Silent` or `PiiSensitive` value then showed in message text. A new
  value on a `PiiSensitive` property becomes a string on the calling thread.
- **`FastPathAsyncSink` turns a `PiiSensitive` value into a string on the
  calling thread.** This applies to a lazy value and to a value passed
  directly. An event without such a property allocates nothing more than
  before.
- **`WithAsyncLogging`, `WithBatching` and `WithPostFiltering` receive resolved
  values from a default pipeline.** A lazy value now runs once for each event,
  on the calling thread, and a `PiiSensitive` value becomes a string there.
  Before, a pipeline with no enricher, no scope and no call context resolved a
  lazy value again on the thread that writes the event. The size check, the
  message text and the event now use the same result. An event with no lazy value
  and no `PiiSensitive` object allocates nothing more than before; a
  `PiiSensitive` string or null adds nothing.
- **An event passed to `Log(LogEvent)` is resolved on the calling thread.** This
  applies to a pipeline built with `AllowExternalEventInjection()`. A lazy value
  runs there, also for an event that a filter drops later, and a `PiiSensitive`
  value becomes a string there. Your event is not changed. An event that needs
  no such work reaches the pipeline as the same instance. An event that your code
  gives to `PipelineBridge.Log` gets the same treatment, with or without that
  setting.
- **Disposing a pipeline built with `WithFastAsyncSink` no longer loses its
  queued events.** `AsyncResource` was null for this sink, so dispose released
  the sinks at once and the queue died with the process. `QuickLogResult.DisposeAsync`,
  the adapters' dispose and a direct dispose of `AsyncResource` now drain the
  queue first and dispose the sinks after it. A stuck sink ends the wait after
  the existing five-second drain time-out. `AsyncResource` is now also set on
  every hot-reload pipeline, because a reload can add the async sink. Dispose
  also drains the queues that earlier hot reloads replaced or removed; those
  events were lost before. A reload that arrives after dispose started applies
  without an async queue. Pinned by `FastAsyncSinkDisposalTests` and
  `FastAsyncSinkReloadDisposalTests`.
- **A sink that times out no longer stops `WithAsyncLogging()`.** A sink that threw
  `OperationCanceledException`, such as an HTTP request that timed out, ended the
  queue's reader for good. The event is now reported to the failure sink and the
  queue goes on.
- `WithFastAsyncSink()` together with `WithFlightRecorder()` wrote debug lines at
  once. The recorder now holds them.

- **The async sink no longer boxes numbers at the handoff.** `FastPathAsyncSink`
  (`WithFastAsyncSink`) boxed each number on the calling thread: 24 bytes for
  `int`, `long`, `double`, `bool`, `DateTime` and `TimeSpan`, and 32 bytes for
  `Guid`, `decimal` and `DateTimeOffset`. It did this also for an event that the
  full queue dropped. A warm sink with a kernel inner sink now allocates 0 bytes
  on both threads for an event of up to 16 properties.
- **The async sink no longer allocates when its drain wakes up.** Each time
  `FastPathAsyncSink` ran out of events and waited for the next one, it
  allocated 104 bytes on .NET 8 and .NET 9 and 96 bytes on .NET 10. An
  application that logs a few lines at a time paid this on almost every line.
- **`SafeCompositeLogger` no longer allocates an enumerator on its kernel
  path.** The enumerator cost 40 bytes for each event.
- **The queue now carries a reference to a reused envelope.** Each sink keeps as
  many spare envelopes as its deepest queue has needed, at most the queue
  capacity. One envelope is about 0.5 KB for up to 8 properties and about
  1.5 KB at 16 properties with both property shapes in use.


## [0.14.1] — 2026-12-28

### Fixed

- **`WithFastRedaction` no longer skips events that leave the kernel path.** The rules ran on the
  kernel path only. An event that took the decorator chain kept its original
  values, in the properties and in the rendered message. That happened with a
  custom filter, async logging, batching or any other option that turns the
  kernel off, on every call through a `ForContext` logger, and on any call with
  a context or an event id. `WithFastEnrichment` had the same gap. Both now run
  on both paths. Calls through the Microsoft.Extensions.Logging adapter with an
  exception, an event id or more than 16 properties are covered too: the
  adapter passed Herald a message that already contained the values. A hot
  reload now installs new rules before it switches sinks, and a reload that
  changes only the level no longer skips them. **Action for users of `WithFastRedaction` on 0.14.0 or
  earlier:** check stored logs for values the rules should have hidden. Not
  covered: context values, values added by `WithFastEnrichment`, events
  injected through `Log(LogEvent)`, and Microsoft logging state that carries no
  template.
- **`WithFlightRecorder()` now records.** The setting was accepted and ignored:
  the policy was dropped between the configuration mapper and the pipeline
  factory, no preset strategy listed the step, the logger rejected
  below-minimum events before the recorder saw them, and the level filter would
  have dropped them again on replay. Herald now adds the step before filtering
  when a recorder is configured. Held events reach the sinks, in order, before
  the event that triggers them. (When two threads log errors at the same
  moment, the second error can arrive between the first one's held events.) It works with async logging, runtime level
  switches and hot reload. **Cost:** a held event is built in full and
  allocates, and `IsEnabled` returns true for held levels. A hot reload
  discards events that are held at that moment.
- **A hot reload that lowers the minimum level now takes effect.** The live
  logger kept the entry level it was built with, so events the new
  configuration accepts were still rejected. A `ForContext` logger created
  before the reload still keeps its old level.
- **The published flight recorder benchmark was invalid.** The 2026-05-14 run
  timed events the logger had rejected. The benchmark now proves that events
  come back before it measures anything.
- **Documentation no longer says that recorder settings need a Pro edition.**
  No such check exists in this repository.

- **A `with` copy of `LogEvent` no longer answers `GetProperty` from the
  original properties.** `LogEvent` caches a property-name index on the first
  `GetProperty` or `HasProperty` call. The compiler-generated copy constructor
  copied that cache, so a copy whose `Properties` were replaced still returned
  the old values. `CompiledRedactionProcessor` builds its output with `with`,
  so after any earlier lookup (a `When` predicate, a filter) a downstream
  `GetProperty` returned the raw, unredacted value. `LogEvent` now has its own
  copy constructor that leaves the cache empty. Equality and hash code now
  cover the positional values only, so the cache state no longer makes two
  equal events compare unequal. Pinned by `LogEventWithCopyIndexTests`.
- **Herald-generated fallback and diagnostic text no longer copies an
  exception message.** When a lazy property factory, a value's `ToString`, the
  message template or a sink throws, Herald writes fallback text and continues.
  That text copied `ex.Message`, and on .NET 8 and later a message often quotes
  its input: `int.Parse("999-12-3456")` gives "The input string '999-12-3456'
  was not in a correct format.". The raw value then sat in a property, the
  rendered `Message`, a SelfLog line, a Trace line or the
  `DiagnosticLogFailureSink` file, where name-based redaction does not see it.
  The text now names the property or sink and the exception type only:
  `[Lazy property 'Ssn' threw FormatException]`,
  `[Property 'Value' ToString threw FormatException]`,
  `[Template error: FormatException] <template>`. One helper (`FallbackText`)
  serves every site: `LogProperty.ResolvedValue`, `LogPropertyEagerResolver`
  (lazy values and PiiSensitive `ToString`), the async envelope,
  `LogEventFactory` (two template-error sites), `RenderingLogger`, the kernel
  Trace fallback, and the Serilog adapter SelfLog lines (sink and sub-logger
  route). `DiagnosticLogFailureSink.FailureRecord.ExceptionMessage` is now always
  empty and marked `[Obsolete]`, and the failure file no longer has an
  `exceptionMessage` field. Not changed: `ExceptionDetailEnricher` still writes
  `exception.message` and `exception.chain` for an exception the application
  logs; a redaction rule on those names masks them. Pinned by
  `ExceptionTextIsolationTests`, `ThrowingValueTests`,
  `SelfLogExceptionTextTests` and a `KernelFanOutFailureIsolationTests` case.
- **A property value whose `ToString` throws no longer escapes the logging
  call.** Before, it escaped from `LogEventFactory.Create` (size check), from
  the eager resolver for a PiiSensitive value (standard and deferred factory
  paths), and later from a formatter such as `MessagePackLogFormatter`. The
  factory now replaces such a value once with fallback text, and the eager
  resolver guards its own `ToString`. Proven for the fast, standard and deferred
  factory paths and for MessagePack serialization of the event; other ways to
  make a call throw are not claimed here.
- **A SelfLog writer that throws no longer stops later sinks.** `SelfLog`
  is called from inside sink error handling; a throwing writer escaped that
  handling and the sinks after the failing one missed the event. A writer
  exception is now ignored.

### Added

- **`RedactionMode.KeyedHash`.** HMAC-SHA256 under a key on the rule
  (`CompiledRedactionRule.HashKey`, `RedactionRule.HashKey`; init-only, so
  existing constructor calls are unchanged). Output: `hmac-sha256:` plus 32
  lowercase hex characters. A keyed rule without a key of at least 16 bytes
  is rejected when `CompiledRedactionProcessor`, `FastPathRedactor` or
  `RedactionProcessor` is built. The DSL accepts `keyedHash <field>`;
  `RedactionRuleParser.Parse(rule, hashKey)` attaches the key, so the key never
  appears in rule text. Each processor, and the parser, keeps its own copy of
  the key, so a caller that clears or reuses its array afterwards changes
  nothing. `RedactionMode.Hash` is unchanged. It has no key, so a
  low-entropy value such as an SSN can be recovered by hashing every candidate;
  use `KeyedHash` for identifiers. Pinned by `KeyedHashRedactionTests`.

### Tests

- `OrphanedSectionWarningTests`, `LiveLogCaptureTripleFixTests` and
  `SinkProviderRecoveryTests` now run in collections with
  `DisableParallelization`. Each one reads process-wide state (`Console.Error`,
  `RejectedEventBroadcaster`, `SinkAssemblyCatalog.LoadOverride`) that a
  parallel test can change, and each failed intermittently on net9.0 during
  this change.

## [0.13.0] — 2026-08-07

Additive release: four short-vocabulary level aliases. Binaries are
functionally unchanged for existing consumers; no key, wire, or behavior
change of any kind.

### Added

- **Short-name level aliases.** `KnownLogLevels.Trace`, `.Info`, `.Warn`,
  and `.Critical` are now available as aliases returning the SAME
  `LogLevel` instances as `Verbose`, `Information`, `Warning`, and
  `Fatal` respectively — identical keys, identical registry identity,
  identical wire behavior. Code written against the short vocabulary
  compiles unchanged; nothing new exists at runtime. The alias contract
  (reference identity, no new wire keys, exactly four) is pinned by
  `KnownLogLevelAliasTests`.

## [0.12.12] — 2026-08-07

Housekeeping release: binaries are functionally unchanged for every
consumer. No public API change; nothing in Herald.DemoApp or the
Herald.Sinks ecosystem is affected.

### Changed

- **RootNamespace is now `Herald`** (was `MMP.Herald`). Source files
  declare explicit namespaces, so the compiled public API is identical;
  the change affects only default namespaces for new files and default
  embedded-resource manifest names.

### Fixed

- **Embedded sample-log lookup tracked the RootNamespace change.** The
  primary manifest-resource name in `SampleDataGenerator.LoadEmbeddedSample`
  still used the old `MMP.Herald.…` prefix, so every lookup fell through
  to the slower name-scan fallback. The fast path now resolves again.

## [0.12.11] — 2026-08-01

Reliability release: sink auto-registration now survives lazy assembly
loading, and several failure paths that degraded silently now speak up.
No API removals; one additive public constructor overload.

### Fixed

- **Sink auto-registration load gap.** A referenced `MMP.Herald.Sinks.*`
  package whose assembly was never loaded never ran its generated
  `[ModuleInitializer]`, so its provider never reached
  `LogSinkProviderRegistry.Default` and the pipeline silently substituted
  a no-op sink. Hit by any consumer combining a builder verb like
  `WithHttpJsonSink(...)` with the package reference but no direct type
  use — and by every JSON-config pipeline, which references no sink code
  at all. Resolution on the default registry now self-heals: a new
  internal `SinkAssemblyCatalog` maps all 89 first-party sink kinds to
  their owning assemblies, force-loads the assembly, and runs its module
  constructor (`Assembly.Load` alone is not enough — module initializers
  run lazily on first module *access*). "dotnet add package is the whole
  workflow" is now true as documented.
- **Per-pipeline registry snapshots go stale.** Pipeline builds copy the
  provider registry at build time; a provider registered afterwards
  (late plugin load, resolve-time recovery) was invisible to the copy.
  Snapshot registries now carry a fallback chain to their seed
  (additive `LogSinkProviderRegistry(fallback)` constructor). Isolated
  test registries stay isolated — the chain only reaches `Default` if
  the seed was `Default`.
- **Silent pipeline-step drop (fluent path).** A
  `PipelineStrategy.Custom(name)` step with no registered handler and no
  matching custom decorator was silently omitted from the assembled
  pipeline — a consumer who typed `.Custom("retry")` without loading the
  plugin shipped without the protection the step names. The build now
  throws the same actionable error the JSON path
  (`PipelineStrategy.FromNames`) always threw.
- **Release builds skipped a boot-time validator.**
  `EntityKindRegistry.WarnOrphanedSections` warned through
  `Debug.WriteLine`, which is `[Conditional("DEBUG")]` and compiles out
  of shipped packages. It now writes `[Herald] WARN` to stderr in every
  build configuration.
- **Loopback legs failed silently.** Test-loopback file/URL leg
  construction failures were caught and discarded; they still degrade
  gracefully but now emit a stderr warning naming the dead leg and the
  cause.

### Changed

- Sink-kind resolution failures (registry exception and the build-time
  no-op substitution warning) now name the owning NuGet package and the
  explicit `RegisterAll` remedy instead of just the kind string.
- Documented on `SafeCompositeLogger` and `DefaultLogSinkRouterFactory`
  that a null `failureSink` defaults to `NullLogFailureSink`, which
  discards every failure; the QuickLog path threads a diagnostic sink
  automatically.

## [0.12.10] — 2026-07-06

Library source is unchanged from 0.12.9; this release restores a green
CI pipeline and hardens the test suite against hosted-runner
environments. Shipped binaries are functionally identical to 0.12.9.

### Fixed

- **CI: clean-checkout restore.** `NuGet.config` declares a local
  `nupkgs` package source; a `.gitkeep` now guarantees the directory
  exists on a fresh clone, fixing `NU1301` on every CI run.
- **CI: job timeout.** The build-test job's 20-minute ceiling killed
  runs whose tests were still passing — the three-TFM
  (net8/net9/net10) suite needs ~25–30 minutes on a 2-core hosted
  runner. Raised to 45 minutes so only a genuine hang trips it.
- **Tests: four hosted-runner failures.** The hot-reload drain-cap
  test now forces reload overlap deterministically through a
  completion-handler gate instead of a 32-thread race that never
  materializes on 2 cores; the Serilog timestamp local-time test
  guards its local-vs-UTC discriminator, which is unsatisfiable on a
  UTC-timezone host; `FastPathAsyncSink` drain budgets widened from
  2 s to 10 s; and the live-capture drain test empties stray
  broadcaster entries from the old channel before awaiting its
  `Completion`, which can never resolve while an unread entry remains.

### Changed

- **CI: actions on Node 24.** `actions/checkout` v4 → v6 and
  `actions/setup-dotnet` v4 → v5, clearing the Node.js 20 runner
  deprecation.

## [0.12.9] — 2026-06-07

### Fixed

- **OTLP protobuf severity-text resolution.** The protobuf log decoder
  (`OtlpProtobufLogDecoder`) was missing the `SeverityTextToHeraldKey`
  mapping after the Task 9 alias removal, so OpenTelemetry short
  spellings (`TRACE` / `DEBUG` / `INFO` / `WARN` / `FATAL`) resolved to
  `null` and silently fell through to `information`. The decoder now
  applies a case-insensitive severity-text map matching the JSON path,
  which was already correct. Regression coverage added via
  `OtlpDecoderHeraldLevelKeyTests` protobuf-path theory sets.
- **G1.1 crash on whitespace-only severity text.** A `severityText`
  field containing only whitespace threw `ArgumentException` and killed
  the entire ingest batch. Such a value is now treated as absent and
  routed through the existing `optionalLevelDefault` fallback path
  (the pipeline minimum), so a single malformed record no longer drops
  a batch. Regression coverage added via `OtlpDecoderLevelFallbackTests`
  (crash + fallback).

### Changed

- **`HeraldAdapterCore` extracted.** The Serilog adapter slow path
  (destructuring policies, `ICaptureRedactor`) moved into
  `src/Adapters/HeraldAdapterCore.cs` so it can be shared by additional
  log-framework adapters. The public Serilog adapter API is unchanged;
  this is an internal restructuring with no behavioral change.

## [0.10.4] — 2026-05-30

### Fixed

- **Async-sink per-event allocation eliminated.** `SafeCompositeLogger`
  now implements `IKernelSink`, so the `FastPathAsyncSink` drain fans the
  `LogEventBuffer` straight to kernel-aware children at zero per-event
  heap allocation. Previously the composite fan-out implemented `ILogger`
  but not `IKernelSink`, so the async drain took the heap-event path for
  every event even when the terminal sink was itself kernel-aware — the
  sink's documented zero-allocation kernel-inner path was never reached
  in the real pipeline. A 250 kHz / 16-connection async soak measured
  ~162–356 B/event on the async path against 0 B/event on the sync path;
  with this fix the async path matches the sync path at zero per-event
  allocation. A heap `LogEvent` materialises once, lazily, only when a
  legacy (non-kernel) child is present — the same cost the sync chain
  already pays. Behavior is unchanged; this is an allocation/throughput
  correctness fix on the async delivery path.

## [0.10.3] — 2026-05-29

### Added

- **OTLP optional-level default.** OTLP log records carry an optional
  severity. The JSON and protobuf decoders
  (`OtlpJsonDecoder.Decode`, `OtlpProtobufLogDecoder.Decode`) gained an
  additive `LogLevel? optionalLevelDefault = null` parameter. A record
  with no resolvable severity now falls back to that supplied level —
  the pipeline's current minimum — instead of always defaulting to
  `info`. The parameter is optional, so the existing two-argument call
  shape keeps working unchanged and resolves to `info` when no default
  is passed. This is the OTLP half of the level-gating contract: NDJSON
  rejects a level-less record at ingest; OTLP, where severity is
  genuinely optional in the wire spec, defaults it to the floor.

## [0.10.2] — 2026-05-27

### Security

- **Async-sink cross-tenant PII — five-layer fix.**
  `FastPathAsyncSink` defers a log event from the producer thread to a
  background consumer; a `LogProperty.Lazy(...)` closure resolved on
  the consumer thread, where the producer's tenant scope was no longer
  in effect. Latent in shipped code from 0.4.0 onward and byte-identical
  in the Modules/Core mirror. No evidence of exploitation; the fix
  prevents rather than detects.

  The defense lands additively across five layers — default-eager
  capture at the envelope construction boundary (L1, shipped with the
  Lever A handoff below), factory finalization scan in
  `LogEventFactory.Create` and `DeferredLogEventFactory.Create` (L2,
  via the new `LogPropertyEagerResolver`), drain-entry tenant-mismatch
  assertion in `FastPathAsyncSink.ConsumeAsync` (L3, defense-in-depth
  backstop with structured fail-loud reporting), `PiiSensitive`
  force-eager-to-string on the producer thread (L4, the new
  `LogPropertyVisibility.PiiSensitive` instance), and a fail-loud
  diagnostic path replacing the silent exception swallow in
  `ConsumeAsync` (L5, structured `ILogFailureSink` hookup with a new
  `DrainErrorCount` counter). A new `LogEvent.TenantId` init member
  carries the producer-thread tenant stamp through every event the
  factories produce.

  Compile-time enforcement ships in `MMP.Herald.OSS.Generators`:
  HERALD008–HERALD013 extend the `HERALD0xx` analyzer family to flag
  unsafe `LogProperty.Lazy(...)` capture shapes (`AsyncLocal<T>`,
  `HttpContext` / `IHttpContextAccessor`, `[ThreadStatic]` fields,
  mutable reference fields, `ILogScopeProvider` invocation, plus a
  local-lift suggestion). A `[HeraldDrainSafe(Reason = "...")]`
  attribute on the enclosing method, property, or field is the
  auditable suppression seam — the runtime ctor throws on empty
  reasons and the `HeraldDrainSafeSuppressor` enforces the same
  contract at compile time. Existing `<HeraldStrictMode>true</>`
  (HRLD0002) escalates the new warnings to errors for regulated builds.

  Full posture, threat model, trust boundary, and threat-coverage matrix:
  [Async-sink cross-tenant PII — security posture](https://github.com/mmpworks/Herald.Documentation/blob/main/prose/herald-oss/explanation/security/async-sink-cross-tenant-pii-posture.md).
  Structured record: [`data/herald-oss/security-postures/async-sink-cross-tenant-pii.json`](https://github.com/mmpworks/Herald.Documentation/blob/main/data/herald-oss/security-postures/async-sink-cross-tenant-pii.json).

### Changed

- **`FastPathAsyncSink` — inline `AsyncEnvelope` is the default
  async-handoff (Lever A).** Replaces the prior `Channel<LogEvent>`
  heap-materialisation path with an inline value-typed envelope on
  `Channel<AsyncEnvelope>`. The producer constructs an `AsyncEnvelope`
  on its stack (header + `[InlineArray(8)]` slot buffer + optional
  overflow array for arity > 8) — zero per-event heap on the producer
  for the 99%+ arity-≤-8 case. The drain reconstitutes a
  `LogEventBuffer` on its own stack for `IKernelSink` inners (truly
  0-alloc system-wide) or a heap `LogEvent` for legacy inners
  (allocation moves from producer to drain thread, not removed).

  Public API unchanged. Measured at 24-conn × 100KHz paced (re-measure
  mean of 3 reps): throughput pacing-locked at ~2.4M/s on both paths;
  B/event 342.8 → 51.2 (~6×); gen0 collections ~6× lower; gen1 ~15×
  lower; gen2 comparable. At 96-conn flat-out oversubscription:
  throughput +100.6% (39.3M → 78.7M/s); B/event 296 → 0.3; max-pause
  delta −24.58ms. Design catalog and paced-regime re-measure report:
  [Lever A async-handoff — design decision](https://github.com/mmpworks/Herald.Documentation/blob/main/prose/herald-oss/explanation/design-decisions/lever-a-async-default.md).

### Documentation

- **Compact-path default-axes-only contract — documented and enforced.**
  `MMP.Herald.Pipeline.Kernel.LogPropertyCompact` carries name and value
  only. Non-default `LogProperty` axes — `CaptureMode`, `Format`,
  `Visibility` — are not representable on the compact slot. The
  canonical-equivalence statement now lives in the XML doc on the type
  and on `ToLogProperty()`: the inflated record is canonically
  equivalent to a direct `LogProperty(name, value)` because no
  non-default-axis information is present to lose. A caller that needs
  a non-default axis routes through the full `LogProperty` path.

  Compile-time enforcement: HERALD014 in
  `MMP.Herald.OSS.Generators` flags `LogProperty.Silent(...)`,
  `LogProperty.Lazy(...)`, and the named-axis `LogProperty` constructor
  when they flow into a compact-path API. Severity is Warning by
  default; `<HeraldStrictMode>true</HeraldStrictMode>` (HRLD0002)
  escalates the warning to an error.

  Full design-decision posture and the dual-register prose:
  [Compact-path default-axes-only — design decision](https://github.com/mmpworks/Herald.Documentation/blob/main/prose/herald-oss/explanation/design-decisions/compact-path-default-axes-only.md).
  Structured record: [`data/herald-oss/design-decisions/compact-path-default-axes-only.json`](https://github.com/mmpworks/Herald.Documentation/blob/main/data/herald-oss/design-decisions/compact-path-default-axes-only.json).

## [0.10.1-rc.1] — 2026-05-27

Performance release candidate. Collapses the high-arity typed-args
cliff in the interceptor generator and tightens the runtime naming-cache
path. No public API change — the surface is identical to 0.10.0; only
emit shape and an internal cache key change.

### Changed

- **Typed-args high-arity interceptor perf fix.** A lane-inlining gate
  in the interceptor generator collapses the arity-12/16 cliff. A
  16-property typed-args call site that previously measured ~82 ns now
  measures ~46 ns and stays zero-allocation. The arity curve is smooth
  across the swept range; lower-arity call sites and the reject sweep
  are unaffected.
- **Runtime naming-cache path improvement.** The name-resolver cache now
  keys on reference identity and guards inserts to interned strings only.
  This is a runtime-path change behind the existing public surface.

## [0.10.0] — 2026-05-26

Public-API release. Adds a generic network-sink builder seam, a
multi-filter compose seam on the pipeline, and humanized component
display names for the pipeline config surface. The 0.9.0 package id
on nuget.org predates these additions and is superseded by 0.10.0.

### Added

- **`WithNetworkSink(kind, endpoint)` on `QuickLogBuilder`.** A generic
  network-sink builder seam: declare a network sink by kind and endpoint
  without a kind-specific fluent method. New public surface — the reason
  this is a minor bump.
- **Multi-filter compose seam on the pipeline.** Compose more than one
  level/category filter on a single pipeline; filters apply in declared
  order.
- **Humanized component display names.** Pipeline components surface a
  readable display name for config UIs in place of raw type names.

## [0.4.0] — 2026-05-18

V1.1 perf-tightening for the multi-policy interceptor. Consumers who
commit at build time to the default Pascal naming policy
(`<HeraldNamingPolicyAssertion>Default</>`) now get a leaner emit:
per-call-site single-lane interceptor, no switch dispatch, no
`CurrentPolicyKind` read, no kind cache. Closes the residual ~4 ns
gap between V1 (~31 ns) and the pre-regression baseline
(26.64 ns) for asserting consumers — measured 27.32 ns
`Herald_FourProps_NullSink` under assertion vs 31.20 ns unasserted.

Multi-policy emit is unchanged for non-asserting consumers. Both
paths preserve the V1 schema-contract win: template tokens drive
property names regardless of caller variable names.

The real-sink bench (`RealSinkBenchmarks`) settles the
"does the dispatch gap survive a real sink?" question: file sink
and counter sink land within 0.7 ns of null sink (all async-buffered;
per-emit cost is dispatch + buffer-fill regardless of sink shape).
The assertion's 4 ns win is consumer-observable across every
realistic sink configuration.

Two commits: `1f07a99` (forward-compat seams — R1 per-arity
`LogCompactN`, R3 `HeraldPipelineComposition` MSBuild surface, R4
partial interceptor class) and `cde7e7e` (V1.1 implementation —
`HeraldNamingPolicyAssertion` MSBuild property + single-lane emit +
HRLD0051 analyzer + HRLD0011 validation + `NamingPolicyAssertion`
field on `[assembly: HeraldBuildAssertion]`).

### Added

- **`<HeraldNamingPolicyAssertion>` MSBuild property.** Consumer-side
  assertion that the build commits to a single naming policy. V0.4.0
  recognises `Default` (asserts default Pascal). Unset preserves the
  V1 multi-policy emit. When asserted, the interceptor generator
  emits a per-call-site single-lane interceptor; the dispatcher's
  switch + kind-cache + `CurrentPolicyKind` read are all elided.
- **HRLD0051 analyzer.** Warns when `WithNamingPolicy(...)` or
  `InstallNamingPolicy(...)` is called in an assembly that has
  asserted `<HeraldNamingPolicyAssertion>Default</>`. Local-assembly
  only; cross-assembly transitivity is V2 territory. Strict-mode
  (`<HeraldStrictMode>true</>`) escalates to error.
- **HRLD0011 diagnostic.** Validates the
  `<HeraldNamingPolicyAssertion>` value at build time. Only
  `Default` is recognised in V0.4.0; unknown values fail the build
  with a "valid values" message.
- **`<HeraldPipelineComposition>` MSBuild property** + matching
  `HeraldPipelineCompositionAttribute` auto-emitted via
  `build/Herald.OSS.targets`. V0.4.0 recognises `Dynamic` (the only
  current valid value); HRLD0010 validates. V2 will add
  `SingleKernelSink` as a new valid value without breaking V0.4.0
  consumers.
- **`HeraldBuildAssertionAttribute.NamingPolicyAssertion`** — new
  init-only string property carrying the asserted policy name
  (empty when unset). Binary-additive change; existing readers
  ignore it.
- **Internal per-arity `LogCompactN` methods** on `StructuredLogger`
  (arity 1..8). Forward-compat seam; not yet wired into the V1.1
  emit. Reserves the door for future generator-emit shapes that
  bypass caller-side buffer construction.

### Changed

- **Interceptor class emission**: `file static class
  HeraldInterceptors_<hash>` → `internal static partial class
  HeraldInterceptors_<hash>`. Unblocks V2's per-call-site
  specialization layered as sibling `.g.cs` files. No consumer-side
  behavior change.
- **`BakedPolicies` field on `[assembly: HeraldBuildAssertion]`**
  reflects the asserted state: `"Pascal"` when asserted, the V1
  `"Pascal,Snake,Camel"` when unasserted.

### Documentation

- `docs/diagnostics/HRLD-codes.md` — new HRLD0010, HRLD0011, HRLD0051
  entries; property reference table extended; runtime-read examples
  for the build-assertion attribute updated.

## [0.3.0] — 2026-05-17

V1 naming-policy fix. Closes the perf regression introduced in 9cc8940
(bundled `PropertyNamingPolicy` generator change into a config commit)
while delivering the bigger architectural win: a stable template-driven
event schema baked at the consumer's compile time.

Property names now derive from the template tokens, normalized through
the active policy at compile time via the new multi-policy interceptor.
Same template + same policy = same downstream schema across every emit
site, every consumer assembly, every tenant. Downstream consumers
(OTLP exporters, dashboards, audit queries) get a stable schema
contract instead of variable-name accidents at the call site.

Five commits: `472862a` (extract CompileTimeNameResolver + Camel
token-first + public BuiltinPolicy), `692d287` (runtime-floor
cleanup), `af9a8d7` (multi-policy interceptor), `4630edb` (lane-split
+ AggressiveInlining for JIT inlining recovery), `be86249` (honest MEL
allocation framing + matched-TFM Herald numbers).

Bench: `Herald_FourProps` lands at 31 ns (down from the regressed
~56 ns), within ~4 ns of the pre-regression baseline. Allocation-free
across all arities. Three built-in policies (Pascal / Snake / Camel)
all dispatched via baked compile-time literals on every literal-
template call site; custom policies fall through to the runtime
resolver.

### Changed

- **CamelCasePolicy is now token-first**, consistent with PascalCasePolicy
  and SnakeCasePolicy. Property names derive from the template token when
  present; the `ToCamelCase` transform lowercases the first letter on
  names that don't already start lowercase and don't contain underscores
  (mirror of Pascal's restraint, inverted case test). The previous
  CAE-first behavior in `CamelCasePolicy.ResolveAll` is replaced;
  `[HeraldLog]` Camel emission and the runtime typed-args path now
  produce identical property names for any literal-template call site.
  Pre-1.0 alpha; no installed-base migration concern.

- **`BuiltinPolicy` enum is now public.** Lives in
  `MMP.Herald.Templating.BuiltinPolicy` with four values:
  `Pascal` (default, also returned when no policy is installed),
  `Snake`, `Camel`, and `Custom`. The four-value shape is the V1
  contract — future built-in policies extend additively, the V1 four
  stay stable.

- **`StructuredLogger.CurrentPolicyKind` is now public.** Returns the
  `BuiltinPolicy` kind the currently-installed naming policy maps to
  (or `Pascal` when no policy is installed; `Custom` for any
  consumer-supplied non-built-in policy). Used by interceptor-emitted
  dispatch code to pick the right baked-name lane without policy-type
  reflection.

- **Runtime-floor cleanup on the naming-policy dispatch path.** The
  per-logger naming policy is now stored as a nullable
  `IPropertyNamingPolicy?` (null == "use the Pascal default") so the
  multi-policy interceptor can short-circuit through the Pascal lane
  with no extra resolve work. Hit / miss / resolve counters dropped
  from `Interlocked.Increment` to plain `int++` with documented
  drift-tolerant semantics — aligned 32-bit reads/writes are atomic at
  the hardware level on every platform Herald supports, so the
  counters are approximate but never torn. The fallback counter stays
  on `Interlocked.Add` and the compile-time counter stays on
  `Interlocked.Increment` because both are low-frequency. The first-
  dispatch announcement publish is queued to the thread pool via
  `ThreadPool.UnsafeQueueUserWorkItem<T>` so the emitting dispatch
  pays only the `Interlocked.CompareExchange` flip on the hot path.

### Added

- **`CompileTimeNameResolver` (generator-internal).** Shared build-time
  resolver used by `HeraldLogGenerator` and the multi-policy interceptor
  generator. Source selection (token first, then CAE, then `argN`) and
  casing transform are byte-identical to the runtime policies'
  `ResolveAll` output for any (template, CAE, policy) tuple the
  build-time path can reach.

- **Multi-policy interceptor generator.** Bakes the active naming
  policy's resolved property names into every literal-template
  `StructuredLogger.Info` / `.Warn` / `.Error` / `.Debug` / `.Trace`
  call site in the consumer's compilation. Each emitted interceptor
  carries Pascal / Snake / Camel baked lanes selected at dispatch time
  by `StructuredLogger.CurrentPolicyKind`; a custom
  `IPropertyNamingPolicy` falls through the interceptor's `default`
  lane to the runtime resolver (no recursion — interceptor matching is
  keyed by syntactic call-site location, the fall-through call lives
  in the generated file at a different position).
  Explicit `nameN:` override call sites skip the interceptor and stay
  on the runtime path so the documented override contract still holds.

- **`HeraldBuildAssertionAttribute` (`MMP.Herald.Build`).** Assembly-
  level marker emitted by the interceptor generator. Surfaces
  `InterceptorsEnabled`, `StrictMode`, `BakedPolicies`, and
  `InterceptedCallSites` so a host process can confirm at runtime that
  a referenced assembly was built with the expected Herald surface.
  Lookup via `Assembly.GetCustomAttribute<HeraldBuildAssertionAttribute>()`
  is trim-safe and AOT-safe.

- **`buildTransitive/Herald.OSS.props` (NuGet payload).** Auto-applies
  `MMP.Herald.Generated` to consumer projects'
  `InterceptorsNamespaces` and exposes `HeraldInterceptorsEnabled` and
  `HeraldStrictMode` as `CompilerVisibleProperty` items, so a consumer
  who takes a NuGet `PackageReference` on Herald.OSS gets the
  interceptor surface wired up without a manual csproj edit.

- **`HRLD0001..HRLD0099` diagnostic family.** Reserves the range for
  MSBuild-property validation. V1 ships `HRLD0001` (invalid
  `HeraldInterceptorsEnabled`), `HRLD0002` (invalid `HeraldStrictMode`),
  and `HRLD0050` (interceptor surface exceeded the 5,000-site soft
  threshold — operator hint, warning only). Documented in
  `docs/diagnostics/HRLD-codes.md`.

- **`tests/Interceptor.SmokeTests`.** Console smoke that verifies the
  build-assertion attribute lands, the three baked lanes select the
  expected property names per active policy, custom policies fall
  through to the runtime resolver lane, and the diagnostics counters
  reflect interceptor dispatch. Run with
  `dotnet run --framework net10.0 --project tests/Interceptor.SmokeTests`.

- **Cross-path drift coverage.** `CompileTimeNameResolverFixtures` is
  the shared row-based fixture set; `CompileTimeNameResolverTests` and
  `PolicyResolveAllFixtureTests` drive every row through the build-time
  and runtime paths respectively, so any divergence between the two
  resolvers fails the build.

## [0.2.3] — 2026-05-16

Bundles three rounds of review findings on the 0.2.2 surface:
restored hooks on the new diagnostics channel (Rosanne), the
sync-disposable disposal-chain fix (Richard's Option C), and the
test-coverage gaps Echo identified. All additive; no observable
behavior change for current consumers.

### Fixed

- **`QuickLogResult.DisposeAsync` now reaches sync `IDisposable`
  sinks.** Pre-0.2.3, the disposal chain only awaited
  `_bootstrapResult.AsyncResource.DisposeAsync()` — which is null
  for sync pipelines that don't call `WithAsync()`. Sync sinks
  (file sinks, stream-backed writers, anything with a handle that
  needs release without an async drain) were never disposed
  through the registration's disposal chain. File handles stayed
  open; buffered writes never flushed. The testbench's
  `FINDINGS.md` documented this as Finding 1; it's now closed via
  a parallel `SyncResources` field on `LoggingBootstrapResult`
  that the disposal walker traverses after `AsyncResource`.
  Disposal failures route through `ILogFailureSink` so a single
  throwing disposable doesn't block the rest of the chain.

### Added

- **`NoticeSeverity` (rank-based record).** Three canonical
  instances (`Info` = 0, `Warning` = 1, `Error` = 2) with an
  `Includes(required)` comparison. Same shape as `HeraldEdition`.
  Added as a positional parameter on `RuntimeNotice` so
  subscribers can route on tier (pager on Error, dashboard on
  Warning, debug console on Info).

- **`HeraldRuntimeMessagesInstance.OnNoticeDropped` event.** Fires
  when a notice is evicted from the recent-notices buffer because
  the buffer was full. A subscriber watching for chatty publishers
  uses this to see which notices were lost — `DroppedNoticeCount`
  gives the total; this event gives the identities.

- **`HeraldRuntimeMessagesInstance.FallbackSubscriber`.** Optional
  `Action<RuntimeNotice>?` invoked when `Publish` finds no
  subscribers on `OnNotice`. Gives a host that hasn't wired live
  observation a place for unwatched notices to land (typically
  `Trace.WriteLine` or stderr). Mirrors the kernel-failure-sink
  fallback pattern. Default `null` = current silent behavior.

- **`BoundedNoticeBuffer<T>.OnEvicted` event.** Fires when an
  entry is evicted at enqueue time. Backs the `OnNoticeDropped`
  forwarding on the runtime-message channel and is exposed
  directly so any other consumer composing the buffer can observe
  evictions. Handler exceptions are swallowed — buffer integrity
  must not depend on subscriber discipline.

- **`PipelineAssemblyBuilder.TrackSyncResource(IDisposable?)`.**
  Mirrors `TrackAsyncResource` for sync-only disposables. Used
  internally by the pipeline factory's auto-tracking; available
  to downstream consumers that build custom assembly paths.

- **`LoggerComposition.SyncResources`** and
  **`LoggingBootstrapResult.SyncResources`** — new optional
  `IReadOnlyList<IDisposable>?` fields carrying sync sinks
  tracked during pipeline assembly.

- **`DiagnosticLogFailureSink.DroppedEntryCount`.** Property
  surfacing the bounded buffer's dropped-entry count — useful for
  diagnostic dashboards showing "N of M total failures."

### Changed

- **`HeraldRuntimeMessagesInstance.Publish`** gained a
  severity-explicit overload. The original `Publish(source,
  message, properties)` overload still exists and forwards with
  `NoticeSeverity.Info`. Source-compatible for pre-0.2.3 callers.

- **`DefaultLogPipelineFactory` auto-registers IDisposable /
  IAsyncDisposable sinks** with the pipeline assembly builder so
  the disposal chain can reach them. `SafeCompositeLogger.Children`
  flatten on registration; single-sink pipelines register the
  sink directly. Async-disposable sinks land on
  `TrackAsyncResource` (drain semantics); sync-only sinks land on
  `TrackSyncResource`.

### Tests added

30 new tests across:

- `tests/Diagnostics/NoticeSeverityTests.cs` — rank ordering,
  Includes, ToString, value equality.
- `tests/Diagnostics/HeraldGenSourceTests.cs` — pins
  `RuntimeNotice` token value (`@herald.runtime.notice`).
- `tests/Diagnostics/HeraldRuntimeMessagesTests.cs` — severity
  default + override, null-properties normalization,
  `OnNoticeDropped` firing + suppression + throw-isolation,
  `FallbackSubscriber` firing only when no live subscribers
  exist, static-facade isolation against non-default hosts (the
  G1.1 gap Echo identified).
- `tests/Diagnostics/BoundedNoticeBufferTests.cs` — `OnEvicted`
  event firing + throw-isolation, capacity-one and large-capacity
  boundaries.
- `tests/Failures/DiagnosticLogFailureSinkTests.cs` (NEW file) —
  eviction count, file-mirror auto-create-parent, concurrent
  ReportFailure file-line integrity, oldest-first ordering.
- `tests/Quick/SyncDisposableSinkLifecycleTests.cs` (NEW file) —
  Finding 1 regression coverage at the
  `PipelineAssemblyBuilder` surface: SyncResources populated on
  tracked disposables, in registration order, with null entries
  skipped.

Full OSS suite: 313/313 on net10. Multi-TFM clean on net8/9/10.

## [0.2.2] — 2026-05-16

Closes the runtime-notice leak the multi-tenant testbench surfaced.
The naming-policy announcement event was routing through the user's
logging pipeline — `StructuredLogger.FireAnnouncement()` called
`this.Log(...)` so the announcement landed in whatever sinks the
consumer wired. In multi-tenant deployments that meant per-tenant
sinks received framework messages the tenant's application never
logged. The wall the consumer built was breached by the framework
itself.

This release splits runtime signals onto a separate process-wide
channel. User pipelines never see them. Consumers who want
diagnostic visibility subscribe to the channel.

### Fixed

- **Naming-policy announcement no longer leaks into user sinks.**
  `StructuredLogger.FireAnnouncement()` now publishes to
  `HeraldRuntimeMessages` instead of calling `Log()` on itself.
  Per-tenant bridges, file sinks, and other user-wired channels see
  only application events. Consumers who relied on the announcement
  appearing in their user sinks should subscribe to
  `HeraldRuntimeMessages.OnNotice` instead.

- **Throwing subscribers to `HeraldRuntimeMessages.OnNotice` no
  longer propagate into framework code.** Each subscriber runs
  inside its own try/catch. A buggy debug-console handler can no
  longer take down the user's `logger.Info(...)` call. Every other
  subscriber on the invocation list still receives the notice.

### Added

- **`MMP.Herald.Diagnostics.HeraldRuntimeMessages`** — process-wide
  static channel for framework-emitted notices. Forwards to
  `HeraldHost.Default.RuntimeMessages`. Exposes `OnNotice` event,
  `RecentNotices` snapshot (oldest-first, bounded), `ClearRecent`,
  and `Publish`.

- **`MMP.Herald.Diagnostics.HeraldRuntimeMessagesInstance`** —
  per-host instance form. Tests and multi-tenant scenarios that
  need channel isolation construct their own `HeraldHost` and use
  `host.RuntimeMessages` directly. Mirrors the `HeraldRegistry` /
  `HeraldRegistryInstance` pattern established in 0.2.0.

- **`MMP.Herald.Diagnostics.BoundedNoticeBuffer<T>`** — thread-safe
  bounded FIFO with eviction and dropped-count tracking. Composed
  by both `HeraldRuntimeMessagesInstance` and
  `DiagnosticLogFailureSink` so the buffer mechanics live in one
  place. Capacity defaults to 64 for runtime notices and 200 for
  failure records (matching the previous `DiagnosticLogFailureSink`
  default).

- **`MMP.Herald.Diagnostics.HeraldGenSource.RuntimeNotice`** —
  reserved `GenSource` token (`@herald.runtime.notice`) stamped on
  every `RuntimeNotice`. A downstream consumer who later bridges
  runtime notices back into their pipeline can preserve the
  provenance marker and let any downstream gate filter on it.

- **`HeraldHost.RuntimeMessages`** — new instance property
  exposing this host's runtime-notice channel. Mirrors
  `host.Pipelines`.

- **`DiagnosticLogFailureSink.DroppedEntryCount`** — new property
  surfacing the bounded buffer's dropped-entry count, useful for
  diagnostic dashboards that want to indicate "you're seeing N of
  M total failures."

### Changed

- **`DiagnosticLogFailureSink` now composes `BoundedNoticeBuffer<T>`.**
  The buffer mechanics (queue, eviction, snapshot, thread-safe
  write) moved into the shared `BoundedNoticeBuffer<T>` type. The
  failure sink keeps its file-mirroring concern locally. No
  observable behaviour change for existing consumers; the public
  surface gains `DroppedEntryCount`.

- **The pipeline's minimum-level setting no longer silences the
  naming-policy announcement.** Pipeline minimum-level filters user
  events; framework notices live on a separate channel and are not
  subject to user-level rules. An operator who sets
  `MinimumLevel=Warn` still receives the announcement via
  `HeraldRuntimeMessages`.

## [0.2.1] — 2026-05-16

Two-phase release. The first phase fixed two silent-drop paths on top
of 0.2.0 (kernel failure-sink wiring, WithContext kernel orphan). The
second phase reconciled 0.2.0's residue strip with the broader Herald
architectural philosophy that consumer-facing hooks stay present in
OSS even when OSS itself enforces nothing against them. The
"Restored" and "Added" sections below capture the restored hooks;
"Deferred" lists what stays out pending a future release.

### Fixed

- **Kernel path now routes sink failures through the configured failure
  sink.** Previously, a throwing sink on the kernel fast path fell
  through to `System.Diagnostics.Trace.WriteLine` even when the pipeline
  was wired with an `ILogFailureSink` — the chain path (`SafeCompositeLogger`)
  reported failures through the sink, but the kernel did not. Now both
  paths share the same shape: when a failure sink is configured, the
  kernel synthesizes a `LogEvent` from the buffer's level, category,
  template, message, time, and event id, and hands it to
  `ILogFailureSink.ReportFailure(...)`. When no failure sink is wired the
  kernel still falls back to `Trace.WriteLine` with the
  `[Herald.OSS] kernel sink threw` prefix — the previous behaviour for
  vanilla pipelines is unchanged.
- **`WithContext` children now share a kernel holder with the parent.**
  Previously, a child logger built via `StructuredLogger.WithContext(...)`
  captured the parent's `LogKernel` delegate by value at construction.
  A subsequent `SwapKernel` on the parent (hot reload) updated the
  parent's view but left the child dispatching through the orphaned old
  kernel — long-running scope-bearing loggers (per-request ASP.NET
  loggers, typically) kept routing events to retired sinks. The kernel
  now lives behind an internal `KernelHolder` that the parent and every
  child reference together; a swap on the parent is observed by every
  child on the next dispatch.

### Restored

- `HeraldEdition` record + `ILogSinkProvider.MinimumEdition` (B-2).
  Originally stripped in 0.2.0; restored as an Enterprise-gotcha hook
  per the "hooks present even if not used" architectural philosophy.
  OSS does not enforce against the value; downstream commercial
  wrappers read the well-known property to surface tier intent
  through the same hook Dashboard already renders.
- `GenSource` field on `LogEvent` and `LogEventBuffer` + the
  `GenSourceGatedSink` decorator and its `IKernelSink`-aware
  `GenSourceGatedKernelSink` variant (B-3). The provenance-gate
  primitive is the multi-tenant routing hook upstream consumers
  depend on. OSS does not stamp `GenSource` by default and does not
  wrap any sink with the gate by default; out-of-the-box behavior is
  unchanged.

### Added

- `HeraldTenant.TenantAdmissionPolicy` delegate plus tenant-scope-aware
  single-arg registry lookup, `Register`, and `TryRegister` paths on
  `HeraldRegistryInstance` (B-1). Closes a refactor regression where
  `HeraldRegistry.Get(name)` hardcoded `HeraldTenant.Default` instead
  of consulting `HeraldTenantScope.Current`. Multi-tenant hosts that
  set a scope now see their tenant honoured on every single-arg
  lookup. Tenants can also reject inbound registrations via a
  delegate without the registry-instance having to know per-tenant
  policy.
- `HeraldRegistryInstance.OnTenantRegistration` event plus static
  forwarder on `HeraldRegistry` (B-4). Observation hook for
  `(tenantName, providerKey)` pairs at the moment of registration.
- `HeraldRegistryInstance.OnTenantLookupMissed` event plus static
  forwarder on `HeraldRegistry` (B-5). Observation hook for
  `(tenantName, providerKey)` pairs at the moment a tenant-scoped
  lookup falls back to default.
- `HeraldRegistryInstance.AllowDefaultAndScopedCoexistence` strict-mode
  bool guard (B-6). Default `true` preserves prior behavior; setting
  to `false` throws when both a default and a tenant-scoped
  registration would coexist for the same key, surfacing the
  ambiguity at composition time rather than first lookup.
- Unit tests `KernelFanOutFailureIsolationTests.Failure_sink_receives_synthesized_event_when_wired`
  and `...Trace_fallback_fires_when_no_failure_sink_is_wired` pinning
  the dual reporting paths.
- Unit test file `WithContextKernelOrphanTests` pinning parent ↔ child
  kernel sharing, swap propagation in both directions, swap-to-null,
  and grandchild holder sharing.
- Unit test files `HeraldEditionTests` (B-2 ranking + Includes
  semantics), `GenSourceGatedSinkTests` (B-3 gate accept/reject,
  fast path, callback shape, kernel-path overload),
  `HeraldTenantAdmissionPolicyTests` + `HeraldTenantScopeRegistryContractTests`
  (B-1), `OnTenantRegistrationEventTests` (B-4),
  `OnTenantLookupMissedEventTests` (B-5), `TenantCoexistenceGuardTests`
  (B-6).

### Deferred

- `ExternalSourceRegistrar` plus `IRegistrarStore`,
  `RegistrarSnapshot`, `FileRegistrarStore`, `NullRegistrarStore`,
  `RegistrarJsonContext` (B-7). The operational layer on top of the
  B-3 gate — HMAC-derived keys, anti-replay timestamp lock,
  pluggable persistence, hot-reload replay. The gate primitive in
  B-3 is independently usable; this is the multi-tenant
  registration surface that turns it into a working operational
  layer. Plan documented in
  `Herald/wiki/designs/b7-external-source-registrar.md`.

## [0.2.0] — 2026-05-15

Coordinated breaking-changes release. No external adopters yet — the
window for cheap breaking changes is now. The three changes below are
the kind of residue and bug fix that's expensive to land after 1.0.

### Removed (breaking)

- **`HeraldEdition` type and `MinimumEdition` property on
  `ILogSinkProvider`.** Herald.OSS is a single-edition distribution
  with no runtime gate; the type and the property surface were inert
  plumbing. Sink authors that previously declared
  `public HeraldEdition MinimumEdition => HeraldEdition.Community;`
  remove the line. Commercial wrappers that want to keep an edition
  badge can layer it back on as their own type.
- **`HeraldTenant.EnsureAllowedForCurrentEdition` method.** The OSS
  implementation was an empty body; gate enforcement is downstream-
  only. The two call sites in `HeraldRegistryInstance` are removed.
- **`GenSource` field on `LogEvent`, `LogEventBuffer`,
  `LogEventFactory`, `DeferredLogEventFactory`,
  `ILogEventFactory`, and the `_genSource` plumbing through
  `StructuredLogger`, `DefaultLogPipelineFactory`, `HotPathLogger`,
  and `WindowedMeanLogger`.** The provenance gate was already absent
  from the OSS distribution; the field was inert. Downstream
  commercial wrappers that need a provenance carrier can stamp the
  value into `Context["gen_source"]` instead.

### Changed (breaking)

- **`StructuredLogger.IsXxxAcceptable` and
  `HotPathLogger.IsXxxAcceptable` are now properties, not fields.**
  Source-compatible: `if (logger.IsDebugAcceptable) ...` keeps
  binding to the same member name. Binary-breaking for pre-compiled
  consumer assemblies that linked the field by `ldfld`; recompile
  against 0.2.0 to restore. The property getter is a single
  `Volatile.Read` so the emitted reject path stays one load plus
  branch.
- **Level-only hot reload now recomputes the per-known-level accept
  booleans.** A `RecomputeAcceptables` hook on the outer
  `StructuredLogger` is called from the level-only branch of
  `HotReloadableLoggingBootstrap.ExecuteReload`. Without this hook,
  a level-only reload that lowered the minimum left source-gen-
  emitted reject sites reading the stale field value — events at
  the newly-accepted levels were silently dropped.

### Added

- Unit test `IsXxxAcceptableHotReloadTests` pinning the
  IsXxxAcceptable property values at construction and after a
  RecomputeAcceptables call that lowers, raises, or clears the
  minimum.

## [Unreleased]

### Migration

**Default property naming flipped to PascalCase.** Herald 1.0 matches the
.NET ecosystem convention used by Serilog, Microsoft.Extensions.Logging,
and NLog. Calls of the form `logger.Info("user {UserId} signed in", userId)`
now emit the property as `UserId` instead of `userId`.

**This will break adapter-wrapped sinks that key on 0.x property names.**
If you wrap Serilog, Seq, Splunk, or any downstream system whose dashboards,
SIEM rules, or queries were built against pre-1.0 camelCase output, the
rename will silently change the wire format. The mitigation is one line:

```csharp
builder.WithNamingPolicy(PropertyNamingPolicy.Camel);
```

Pin to `Camel` to preserve 0.x behavior. Or run a coordinated cutover:
update the downstream schema first, then drop the override and adopt the
new default.

`Snake` is also available for OpenTelemetry-aligned consumers. Per-method
override via `[HeraldLog(NamingPolicy = "...")]` ships in 1.0.

### Added

- `KernelBufferAdapter.MaterializeAndRender(in LogEventBuffer)` —
  public helper for sinks implementing `IKernelSink` that need a
  fully-materialised heap `LogEvent` with rendered Message at the
  boundary. The four built-in addon sinks
  (`StreamingArchiveLogger`, `CrashSafeRingBuffer`, `LiveLogCapture`,
  `DirectTransformerLogger`) now implement `IKernelSink` via this
  helper. Third-party sink authors porting from `ILogger.Log(LogEvent)`
  can do the same with a one-line method body.
- `QuickLogResult.KernelDiagnostic` reports kernel eligibility at
  pipeline construction. The record carries `KernelEligible` and a
  human-readable `RejectionReason` from `KernelEligibility`.
- Public-release scaffolding: `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`,
  `SECURITY.md`, `CHANGELOG.md`, `.github/workflows/ci.yml` (build +
  test on net8/net9/net10 + NuGet pack smoke), PR and issue templates.

### Changed

- **Sink contract unified.** Every routed sink must now implement
  `IKernelSink` for the kernel fast path. Every built-in Herald.OSS
  sink — console, file, JSON, null, archive, ring-buffer, SSE
  capture, channel — implements both `ILogger` and `IKernelSink`, so
  default pipelines emit at kernel speed automatically. Custom sinks
  that skip `IKernelSink` fall back to the chain path; the
  disqualifying sink is named in `KernelDiagnostic.RejectionReason`.
- `KernelMixedSinkBenchmarks` reflects the strict eligibility check:
  a pipeline with a non-`IKernelSink` bridge runs the chain path at
  812.47 ns / 1,160 B per emit (vs 28.54 ns / 0 B for pure kernel).

### Removed

- `MaterializingKernelSink` and `IStructuredOnlySink` — the auto-wrap
  path introduced earlier in this development cycle is removed. With
  every built-in sink implementing `IKernelSink` directly, there is
  no legacy sink to wrap and no marker interface to opt into.
- `KernelDiagnostic.LegacySinks` and the `LegacySinkInfo` record —
  no longer meaningful when every sink is required to implement
  `IKernelSink`. The diagnostic now reports only `KernelEligible`
  and `RejectionReason`.

## [0.1.0] — 2026-05-14

Initial open-source bootstrap. Forked from Herald.Core at commit
`98d23fd` with edition-gating machinery, the provenance gate, and
distribution-hardening tooling removed. See `FORK_SCOPE.md` for the
authoritative list of what was stripped and why.

### Added

- Apache 2.0 licensed structured logging core for .NET 8 / 9 / 10.
- Kernel fast path: stack-allocated `LogEventBuffer` passed by `ref`
  to sinks that implement `IKernelSink`; zero-allocation emit on the
  common path.
- Four accept-path call shapes: typed-args, `params ReadOnlySpan<LogProperty>`,
  the interpolated string handler, and the level-bound interpolated
  variant.
- `LogPropertyCompact` typed-slot representation that avoids boxing
  value-type properties through to the kernel.
- Source generator `[HeraldLog]` for `static partial` log methods.
- Pipeline decorator strategy: swappable, filtering, async, rendering,
  batching, fanOut, flightRecorder, postFiltering, eventProcessing,
  plus a registry for custom decorators.
- Hot-reload via JSON config; atomic pipeline swap with zero event
  loss across the cutover.
- Destructuring policies, multi-tenancy via per-tenant
  `StructuredLogger`, MEL adapter (`HeraldLoggerProvider`),
  flight-recorder ring buffer with trigger-level drain, UTF-8 JSON
  formatter.
- AOT-clean: `IsAotCompatible`, `EnableAotAnalyzer`, and
  `EnableTrimAnalyzer` enabled at the project level.
- Workhorse test suite covering build, kernel fan-out, level
  filtering, multi-tenancy, hot reload, sink isolation, and
  plugin-trust paths (17 tests, all passing on net8 / net9 / net10).
- Benchmark suite under `benchmarking/library/{net8,net9,net10}/`
  (narrow Herald-only across TFMs) and
  `benchmarking/comparisons/net10/` (head-to-head vs Serilog, NLog,
  MEL, ZLogger, log4net).

### Removed (relative to Herald.Core 98d23fd)

- All edition-gating machinery (`HeraldEdition`, `HeraldEditionGate`,
  `src/Licensing/`).
- Provenance-gate sink decorator (`GenSourceGatedSink`,
  `ExternalSourceRegistrar`) and the `GenSource` field plumbing
  through `LogEvent`, `LogEventBuffer`, factories, and bootstrap.
- The `HERALDxxx` analyzer set that warns callers about gated APIs at
  compile time.
- Distribution-hardening tooling (Obfuscar config, promote scripts,
  hardened-output paths).
- `src/Addons/ManagementApi/` — the Management API ships in Herald.Pro.
- `Modules/Core/docs/`, `CLA/`, `manifests/` — documentation seeded
  deliberately rather than inherited.

See `FORK_SCOPE.md` for the authoritative diff.

[Unreleased]: https://github.com/mmpworks/Herald.OSS/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/mmpworks/Herald.OSS/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/mmpworks/Herald.OSS/compare/v0.2.3...v0.3.0
[0.2.3]: https://github.com/mmpworks/Herald.OSS/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/mmpworks/Herald.OSS/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/mmpworks/Herald.OSS/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/mmpworks/Herald.OSS/releases/tag/v0.2.0
[0.1.0]: https://github.com/mmpworks/Herald.OSS/releases/tag/v0.1.0
