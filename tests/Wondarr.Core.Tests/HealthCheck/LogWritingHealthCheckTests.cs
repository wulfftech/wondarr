using Wondarr.Core.HealthCheck;
using Wondarr.Core.Logging;
using Wondarr.Core.Tests.Configuration;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Serilog;
using Xunit;

namespace Wondarr.Core.Tests.HealthCheck;

public sealed class LogWritingHealthCheckTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);

    private readonly TemporaryConfigDirectory _directory = new();
    private readonly FakeTimeProvider _time = new(Start);

    [Fact]
    public async Task Is_ok_on_a_fresh_start_even_with_no_log_file()
    {
        _time.Advance(TimeSpan.FromMinutes(9));

        var result = await CreateCheck().CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Ok);
    }

    [Fact]
    public async Task Is_ok_when_todays_file_was_written_recently()
    {
        _time.Advance(TimeSpan.FromHours(2));
        WriteLog("wondarr-20261127.json", _time.GetUtcNow().AddMinutes(-2));

        var result = await CreateCheck().CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Ok);
    }

    [Fact]
    public async Task Warns_when_there_is_no_file_for_today_after_ten_minutes()
    {
        _time.Advance(TimeSpan.FromMinutes(10));
        WriteLog("wondarr-20261014.json", new DateTimeOffset(2026, 10, 14, 8, 46, 0, TimeSpan.Zero));

        var result = await CreateCheck().CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Warning);
        result.Source.Should().Be("LogWritingHealthCheck");
        result.Message.Should().Contain("wondarr-20261014.json").And.Contain("serilog:");
    }

    [Fact]
    public async Task Warns_when_there_is_no_log_file_at_all_after_ten_minutes()
    {
        _time.Advance(TimeSpan.FromMinutes(11));

        var result = await CreateCheck().CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Warning);
        result.Message.Should().Contain("no log file found");
    }

    [Fact]
    public async Task Warns_when_the_newest_file_has_not_been_written_for_thirty_minutes()
    {
        _time.Advance(TimeSpan.FromHours(2));
        WriteLog("wondarr-20261127.json", _time.GetUtcNow().AddMinutes(-31));

        var result = await CreateCheck().CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Warning);
        result.Message.Should().Contain("wondarr-20261127.json");
    }

    [Theory]
    [InlineData("Information")]
    [InlineData("Warning")]
    [InlineData("Error")]
    [InlineData("Fatal")]
    public async Task Is_ok_when_nothing_else_is_logged_at_the_configured_level(string level)
    {
        // The sink stamps the file with the real clock and this machine's date, so the check reads both too.
        _time.SetUtcNow(DateTimeOffset.UtcNow);
        _time.SetLocalTimeZone(TimeZoneInfo.Local);
        Directory.CreateDirectory(_directory.Paths.LogsDir);
        await using var logger = LoggingSetup
            .Configure(new LoggerConfiguration(), new LogOptions { Level = level }, _directory.Paths, new SecretRegistry())
            .CreateLogger();

        var check = new LogWritingHealthCheck(
            _directory.Paths,
            _time,
            _time.GetUtcNow() - TimeSpan.FromHours(1),
            new SerilogForwarder(logger.ForContext<LogWritingHealthCheck>()));

        var result = await check.CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Ok);
    }

    public void Dispose() => _directory.Dispose();

    private LogWritingHealthCheck CreateCheck() =>
        new(_directory.Paths, _time, Start, NullLogger<LogWritingHealthCheck>.Instance);

    /// <summary>What the app's logger factory does: the class name as source context, the level kept.</summary>
    private sealed class SerilogForwarder(Serilog.ILogger logger) : ILogger<LogWritingHealthCheck>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) =>
            logger.IsEnabled((Serilog.Events.LogEventLevel)logLevel);

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            logger.Write((Serilog.Events.LogEventLevel)logLevel, "{Line}", formatter(state, exception));
    }

    private void WriteLog(string name, DateTimeOffset lastWritten)
    {
        Directory.CreateDirectory(_directory.Paths.LogsDir);
        var path = Path.Combine(_directory.Paths.LogsDir, name);
        File.WriteAllText(path, "{}\n");
        File.SetLastWriteTimeUtc(path, lastWritten.UtcDateTime);
    }
}
