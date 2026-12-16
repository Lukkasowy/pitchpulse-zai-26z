using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PitchPulse.Api.Contracts;
using PitchPulse.Api.Models;
using Xunit;

namespace PitchPulse.Api.Tests;

public class SensorTests : ApiTestBase
{
    [Fact]
    public async Task RegistrationReturnsKeyOnceAndStoresItsHash()
    {
        var login = await LoginAsync();
        using var registration = await SendAsync(HttpMethod.Post, "/api/sensors", new { name = "Pulsometr", seriesId = 1 }, login.AccessToken);
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        Assert.True(registration.Headers.CacheControl?.NoStore);
        Assert.NotNull(registration.Headers.Location);
        var sensor = await ReadJsonAsync<SensorCreatedResponse>(registration);
        Assert.Equal(1, sensor.SeriesId);
        Assert.Equal("Pulsometr", sensor.Name);
        Assert.True(sensor.ApiKey.Length >= 32);

        await using var db = OpenDatabase();
        var saved = await db.Sensors.SingleAsync(TestCancellation);
        Assert.Equal(sensor.Id, saved.Id);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sensor.ApiKey))), saved.ApiKeyHash);

        foreach (var path in new[] { "/api/sensors", registration.Headers.Location.PathAndQuery })
        {
            using var response = await SendAsync(HttpMethod.Get, path, token: login.AccessToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestCancellation));
            var item = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement[0] : json.RootElement;
            Assert.Equal(sensor.Id, item.GetProperty("id").GetInt32());
            Assert.Equal(sensor.CreatedAt, item.GetProperty("createdAt").GetDateTimeOffset());
            Assert.False(item.TryGetProperty("apiKey", out _));
            Assert.False(item.TryGetProperty("apiKeyHash", out _));
        }
    }

    [Fact]
    public async Task SensorEndpointsRequireAdminAndRejectInvalidRegistration()
    {
        var input = new { name = "Pulsometr", seriesId = 1 };
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, "/api/sensors");
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, "/api/sensors/1");
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/sensors", input);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Delete, "/api/sensors/1");

        var login = await LoginAsync();
        await AssertRequestFailsAsync(HttpStatusCode.BadRequest, HttpMethod.Post, "/api/sensors", new { name = "Pulsometr" }, login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.BadRequest, HttpMethod.Post, "/api/sensors", new { name = " ", seriesId = 1 }, login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.UnprocessableEntity, HttpMethod.Post, "/api/sensors", new { name = "Pulsometr", seriesId = 999999 }, login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/api/sensors/999999", token: login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.NotFound, HttpMethod.Delete, "/api/sensors/999999", token: login.AccessToken);
        await using var db = OpenDatabase();
        Assert.False(await db.Sensors.AnyAsync(TestCancellation));
    }

    [Fact]
    public async Task DeletingSeriesRemovesItsSensorsAndMeasurements()
    {
        var login = await LoginAsync();
        var first = await RegisterSensorAsync(login.AccessToken, "Pulsometr A");
        var second = await RegisterSensorAsync(login.AccessToken, "Pulsometr B");
        Assert.NotEqual(first.ApiKey, second.ApiKey);

        using var write = await SendMeasurementAsync(new { value = 150 }, first.ApiKey);
        Assert.Equal(HttpStatusCode.Created, write.StatusCode);
        var measurement = await ReadJsonAsync<Measurement>(write);

        using var deleteSeries = await SendAsync(HttpMethod.Delete, "/api/series/1", token: login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteSeries.StatusCode);
        await AssertRequestFailsAsync(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/sensors/{first.Id}", token: login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/sensors/{second.Id}", token: login.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.NotFound, HttpMethod.Get, $"/api/measurements/{measurement.Id}");

        using var rejected = await SendMeasurementAsync(new { value = 155 }, first.ApiKey);
        await AssertProblemAsync(rejected, HttpStatusCode.Unauthorized);
    }
}
