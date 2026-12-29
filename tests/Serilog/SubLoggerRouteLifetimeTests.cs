#nullable enable

using System.Threading.Tasks;
using FluentAssertions;
using MMP.Herald.Events;
using MMP.Herald.Serilog.Sinks;
using Xunit;

namespace MMP.Herald.OSS.Tests.Serilog;

/// <summary>
/// A hot reload builds a second logger over the same sub-logger routes before
/// it closes the first. The routes must stay open until the last logger closes.
/// </summary>
public sealed class SubLoggerRouteLifetimeTests
{
    [Fact]
    public async Task Shared_routes_close_with_the_last_logger_that_uses_them()
    {
        var route = new CountingRoute();
        var adapter = new SerilogSinkAdapter();
        adapter.AddRoute(route);
        var first = (System.IAsyncDisposable)adapter.CreateSink(null!, null!, null!);
        var second = (System.IAsyncDisposable)adapter.CreateSink(null!, null!, null!);

        await first.DisposeAsync();
        await first.DisposeAsync();
        route.CloseCount.Should().Be(0, "the second logger still uses the route");

        await second.DisposeAsync();
        route.CloseCount.Should().Be(1);
    }

    private sealed class CountingRoute : ISubLoggerRoute
    {
        public int CloseCount { get; private set; }

        public void Accept(LogEvent logEvent) { }

        public ValueTask DisposeAsync()
        {
            CloseCount++;
            return ValueTask.CompletedTask;
        }
    }
}
