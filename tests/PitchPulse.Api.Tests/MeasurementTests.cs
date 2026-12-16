using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using PitchPulse.Api.Models;
using Xunit;

namespace PitchPulse.Api.Tests;

public class MeasurementTests : ApiTestBase
{
    [Fact]
    public async Task SensorWritesToItsOwnSeriesAndLosesAccessAfterRemoval()
    {
        var login = await LoginAsync();
        var sensor = await RegisterSensorAsync(login.AccessToken);

        var history = new DateTimeOffset(2026, 1, 6, 12, 0, 0, TimeSpan.FromHours(1));
        using var first = await SendMeasurementAsync(new { value = 40, timestamp = history.AddTicks(7), seriesId = 2 }, sensor.ApiKey);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.NotNull(first.Headers.Location);
        var saved = await ReadJsonAsync<Measurement>(first);
        Assert.Equal(1, saved.SeriesId);
        Assert.Equal(sensor.Id, saved.SensorId);
        Assert.Equal(40, saved.Value);
        Assert.Equal(history.ToUniversalTime(), saved.Timestamp);
        Assert.Equal(TimeSpan.Zero, saved.Timestamp.Offset);

        var started = DateTimeOffset.UtcNow.AddSeconds(-1);
        using var second = await SendMeasurementAsync(new { value = 220 }, sensor.ApiKey);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        var current = await ReadJsonAsync<Measurement>(second);
        Assert.Equal(220, current.Value);
        Assert.InRange(current.Timestamp, started, DateTimeOffset.UtcNow);

        using var deletion = await SendAsync(HttpMethod.Delete, $"/api/sensors/{sensor.Id}", token: login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
        using var rejected = await SendMeasurementAsync(new { value = 140 }, sensor.ApiKey);
        await AssertProblemAsync(rejected, HttpStatusCode.Unauthorized);

        var retained = await Client.GetFromJsonAsync<Measurement>(first.Headers.Location, TestCancellation);
        Assert.NotNull(retained);
        Assert.Equal(saved.Id, retained.Id);
        Assert.Equal(saved.Value, retained.Value);
        Assert.Equal(saved.Timestamp, retained.Timestamp);
        Assert.Null(retained.SensorId);
    }

    [Fact]
    public async Task InvalidMeasurementsAreRejectedWithoutSaving()
    {
        var login = await LoginAsync();
        var sensor = await RegisterSensorAsync(login.AccessToken);

        using var adminOnly = await SendAsync(HttpMethod.Post, "/api/measurements", new { value = 140 }, login.AccessToken);
        await AssertProblemAsync(adminOnly, HttpStatusCode.Unauthorized);
        using var invalidKey = await SendMeasurementAsync(new { value = 140 }, new string('0', 64));
        await AssertProblemAsync(invalidKey, HttpStatusCode.Unauthorized);

        using var outOfRange = await SendMeasurementAsync(new { value = 221 }, sensor.ApiKey);
        await AssertProblemAsync(outOfRange, HttpStatusCode.UnprocessableEntity);
        using var future = await SendMeasurementAsync(new { value = 140, timestamp = DateTimeOffset.UtcNow.AddMinutes(6) }, sensor.ApiKey);
        await AssertProblemAsync(future, HttpStatusCode.UnprocessableEntity);

        object[] malformed =
        [
            new { },
            new { value = "140" },
            new { value = 140, timestamp = (string?)null },
            new { value = 140, timestamp = 123 },
            new { value = 140, timestamp = "2026-01-06T12:00:00" },
            new { value = 140, timestamp = "2026-01-06T12:00:00Z\n" }
        ];
        foreach (var body in malformed)
        {
            using var response = await SendMeasurementAsync(body, sensor.ApiKey);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest);
        }

        await using var db = OpenDatabase();
        Assert.False(await db.Measurements.AnyAsync(TestCancellation));
    }

    [Fact]
    public async Task MeasurementFiltersIncludeBothEndsAndApplyLimitAfterSorting()
    {
        var start = new DateTimeOffset(2026, 1, 6, 12, 0, 0, TimeSpan.Zero);
        await using var db = OpenDatabase();
        db.Measurements.AddRange(
            new Measurement { SeriesId = 1, Timestamp = start.AddMinutes(-1), Value = 100 },
            new Measurement { SeriesId = 1, Timestamp = start, Value = 110 },
            new Measurement { SeriesId = 2, Timestamp = start.AddMinutes(1), Value = 120 },
            new Measurement { SeriesId = 3, Timestamp = start.AddMinutes(1), Value = 130 },
            new Measurement { SeriesId = 2, Timestamp = start.AddMinutes(2), Value = 140 });
        await db.SaveChangesAsync(TestCancellation);

        const string url = "/api/measurements?series=1,2&from=2026-01-06T13:00:00%2B01:00&to=2026-01-06T12:01:00Z";
        var results = await Client.GetFromJsonAsync<Measurement[]>(url, TestCancellation);
        Assert.NotNull(results);
        Assert.Equal([110d, 120d], results.Select(m => m.Value));

        var latest = await Client.GetFromJsonAsync<Measurement[]>(url + "&sort=-timestamp&limit=1", TestCancellation);
        Assert.NotNull(latest);
        Assert.Equal(120, Assert.Single(latest).Value);
    }

    [Theory]
    [InlineData("series=1,,2")]
    [InlineData("series=0")]
    [InlineData("limit=0")]
    [InlineData("limit=10001")]
    [InlineData("sort=value")]
    [InlineData("from=2026-01-06T12:00:00")]
    [InlineData("from=2026-01-06T12:00:00Z&to=2026-01-06T11:00:00Z")]
    public async Task InvalidMeasurementFiltersReturn400(string query)
    {
        using var response = await Client.GetAsync($"/api/measurements?{query}", TestCancellation);
        await AssertProblemAsync(response, HttpStatusCode.BadRequest);
    }

    // Test współbieżności napisany z pomocą AI. Kolejność zapisu i zmiany zakresu jest dowolna.
    [Fact]
    public async Task ConcurrentWriteAndRangeChangeCannotBothSucceed()
    {
        var login = await LoginAsync();
        var sensor = await RegisterSensorAsync(login.AccessToken);

        var writeTask = SendMeasurementAsync(new { value = 190 }, sensor.ApiKey);
        var updateTask = SendAsync(HttpMethod.Put, "/api/series/1", new
        {
            name = "Tętno",
            minValue = 40,
            maxValue = 180,
            color = "#1f77b4"
        }, login.AccessToken);

        await Task.WhenAll(writeTask, updateTask);
        using var write = await writeTask;
        using var update = await updateTask;

        Assert.True(
            (write.StatusCode, update.StatusCode) is (HttpStatusCode.Created, HttpStatusCode.Conflict)
                or (HttpStatusCode.UnprocessableEntity, HttpStatusCode.OK),
            $"POST returned {write.StatusCode}, PUT returned {update.StatusCode}.");
    }

    private async Task<HttpResponseMessage> SendMeasurementAsync(object body, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/measurements") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-API-Key", apiKey);
        return await Client.SendAsync(request, TestCancellation);
    }
}
