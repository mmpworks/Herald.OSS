#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MMP.Herald.Events;
using MMP.Herald.OSS.Tests.TestSupport;
using MMP.Herald.Pipeline;
using MMP.Herald.Pipeline.Kernel;
using MMP.Herald.Quick;
using MMP.Herald.Templating;
using Xunit;

namespace MMP.Herald.OSS.Tests.Pipeline;

/// <summary>
/// A value tagged <see cref="LogPropertyVisibility.PiiSensitive"/> stays out of
/// text output on every route, also for a line the flight recorder held, and
/// also when the logger has a destructuring rule.
/// </summary>
public sealed class PrivateValuesOnEveryRouteTests
{
    private const string Secret = "4111-SECRET";

    private sealed record Card(string Number)
    {
        public override string ToString() => Number;
    }

    public static IEnumerable<object[]> Cases() =>
        from route in new[] { "sync", "async", "fast async", "batching" }
        from recorder in new[] { false, true }
        from rule in new[] { false, true }
        from hole in new[] { "{card}", "{@card}", "{$card}" }
        from value in new[] { "string", "object", "lazy" }
        select new object[] { route, recorder, rule, hole, value };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_private_value_stays_out_of_text(
        string route, bool recorder, bool rule, string hole, string kind)
    {
        var folder = Directory.CreateTempSubdirectory("herald-private-").FullName;
        try
        {
            var builder = QuickLogBuilder.Create().WithMinimumLevel("information")
                .WithFileSink(Path.Combine(folder, "a.log"));
            builder = route switch
            {
                "async" => builder.WithAsyncLogging(),
                "fast async" => builder.WithFastAsyncSink(),
                "batching" => builder.WithBatching(),
                _ => builder,
            };
            if (recorder) builder = builder.WithFlightRecorder();
            if (rule) builder = builder.Destructure<Version>(v => new { v.Major });
            var result = builder.BuildAndCommit();

            object value = kind switch
            {
                "object" => new Card(Secret),
                "lazy" => (Func<object?>)(() => new Card(Secret)),
                _ => Secret,
            };
            var card = new LogProperty("card", value, Visibility: LogPropertyVisibility.PiiSensitive);
            result.Logger.Debug(LogCategory.App, "held " + hole, card);
            result.Logger.Information(LogCategory.App, "written " + hole, card);
            result.Logger.Error(LogCategory.App, "trigger " + hole, card);
            await result.DisposeAsync();

            var text = string.Concat(Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
            // Below the level: only the recorder keeps this line, and replays it.
            Assert.Equal(recorder, text.Contains("held", StringComparison.Ordinal));
            Assert.Contains("written", text);
            Assert.Contains("trigger", text);
            Assert.DoesNotContain(Secret, text);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class PropertySink : ILogger, IKernelSink
    {
        public List<object?> Values { get; } = new();
        public void Log(LogEvent logEvent) => Values.AddRange(logEvent.Properties.Select(p => p.Value));
        public void Log(in LogEventBuffer buffer) => Log(buffer.ToLogEvent());
    }

    // The recorder replays on the thread of the trigger line. A private number
    // must be text before that, in the culture of the thread that logged it.
    [Fact]
    public async Task A_held_private_number_becomes_text_on_the_thread_that_logged_it()
    {
        var sink = new PropertySink();
        var result = QuickLogBuilder.Create().WithMinimumLevel("information")
            .WithKernelTestSink(sink).WithFastAsyncSink().WithFlightRecorder().BuildAndCommit();
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            result.Logger.Debug(LogCategory.App, "held",
                new LogProperty("amount", 1234.56m, Visibility: LogPropertyVisibility.PiiSensitive));
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            result.Logger.Error(LogCategory.App, "trigger");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
        await result.DisposeAsync();

        Assert.Equal("1234.56", Assert.Single(sink.Values));
    }
}
