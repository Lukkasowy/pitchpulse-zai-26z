using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PitchPulse.Api.Contracts;
using PitchPulse.Api.Security;
using PitchPulse.Api.Services;
using Xunit;

namespace PitchPulse.Api.Tests;

public class AuthenticationTests : ApiTestBase
{
    [Fact]
    public async Task LoginStoresOnlyHashesAndReturnsAnExpiringToken()
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/auth/login", new { username = Username, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var login = await ReadJsonAsync<LoginResponse>(response);
        Assert.Equal("Bearer", login.TokenType);
        Assert.Equal(3600, login.ExpiresIn);
        Assert.Equal(64, login.AccessToken.Length);

        await using var db = OpenDatabase();
        var session = await db.AdminSessions.SingleAsync(TestCancellation);
        Assert.NotEqual(login.AccessToken, session.TokenHash);
        Assert.Equal(OpaqueTokens.Hash(login.AccessToken), session.TokenHash);
        Assert.Equal(TimeSpan.FromHours(1), session.ExpiresAt - session.CreatedAt);
        var administrator = await db.Administrators.SingleAsync(TestCancellation);
        Assert.NotEqual(Password, administrator.PasswordHash);
        Assert.True(BCrypt.Net.BCrypt.Verify(Password, administrator.PasswordHash));
        var json = await response.Content.ReadAsStringAsync(TestCancellation);
        Assert.DoesNotContain("passwordHash", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tokenHash", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("test-admin", "WrongPassword-123!")]
    [InlineData("unknown-admin", "Integration-Test-123!")]
    [InlineData("' OR 1=1 --", "Integration-Test-123!")]
    public async Task InvalidCredentialsDoNotCreateASession(string username, string password)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/auth/login", new { username, password });
        await AssertProblemAsync(response, HttpStatusCode.Unauthorized);
        await using var db = OpenDatabase();
        Assert.False(await db.AdminSessions.AnyAsync(TestCancellation));
    }

    [Fact]
    public async Task LogoutRevokesOnlyTheCurrentSession()
    {
        var first = await LoginAsync();
        var second = await LoginAsync();
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        using var firstLogout = await SendAsync(HttpMethod.Post, "/api/auth/logout", token: first.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, firstLogout.StatusCode);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: first.AccessToken);
        using var secondLogout = await SendAsync(HttpMethod.Post, "/api/auth/logout", token: second.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, secondLogout.StatusCode);
    }

    [Fact]
    public async Task PasswordChangeRevokesAllSessionsAndRejectsTheOldPassword()
    {
        var first = await LoginAsync();
        var second = await LoginAsync();
        const string newPassword = "Changed-Test-Password-456!";
        using var changed = await SendAsync(HttpMethod.Put, "/api/auth/password", new { currentPassword = Password, newPassword }, first.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: first.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: second.AccessToken);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/login", new { username = Username, password = Password });
        Assert.NotNull(await LoginAsync(newPassword));
    }

    [Fact]
    public async Task WrongCurrentPasswordDoesNotChangePasswordOrRevokeTheSession()
    {
        var login = await LoginAsync();
        using var response = await SendAsync(HttpMethod.Put, "/api/auth/password", new { currentPassword = "Wrong-Password", newPassword = "New-Password-123!" }, login.AccessToken);
        await AssertProblemAsync(response, HttpStatusCode.Forbidden);
        Assert.NotNull(await LoginAsync());
        using var logout = await SendAsync(HttpMethod.Post, "/api/auth/logout", token: login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Fact]
    public async Task PasswordValidationChecksLengthAndUtf8Bytes()
    {
        var login = await LoginAsync();
        foreach (var newPassword in new[] { "short", new string('a', 73), new string('ą', 37) })
        {
            using var response = await SendAsync(HttpMethod.Put, "/api/auth/password", new { currentPassword = Password, newPassword }, login.AccessToken);
            await AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity);
        }

        var validPassword = new string('ą', 36);
        using var changed = await SendAsync(HttpMethod.Put, "/api/auth/password", new { currentPassword = Password, newPassword = validPassword }, login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.NotNull(await LoginAsync(validPassword));
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/login", new { username = Username, password = validPassword + "x" });
    }

    [Fact]
    public async Task ExpiredTokensCannotBeUsedAndAreCleanedUpAtLogin()
    {
        var login = await LoginAsync();
        await using var db = OpenDatabase();
        await db.AdminSessions.ExecuteUpdateAsync(update => update.SetProperty(session => session.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), TestCancellation);
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: login.AccessToken);
        var nextLogin = await LoginAsync();
        var sessions = await db.AdminSessions.AsNoTracking().ToListAsync(TestCancellation);
        Assert.Single(sessions);
        Assert.Equal(OpaqueTokens.Hash(nextLogin.AccessToken), sessions[0].TokenHash);
    }

    [Fact]
    public async Task ProtectedEndpointsRequireBearerAndPublicReadsStayPublic()
    {
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout");
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Put, "/api/auth/password", new { currentPassword = Password, newPassword = "New-Password-123!" });
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: new string('A', 64));
        await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: "malformed");
        using var series = await Client.GetAsync("/api/series", TestCancellation);
        using var measurements = await Client.GetAsync("/api/measurements", TestCancellation);
        Assert.Equal(HttpStatusCode.OK, series.StatusCode);
        Assert.Equal(HttpStatusCode.OK, measurements.StatusCode);
    }

    [Fact]
    public async Task EmptyLoginFieldsReturnAListOfValidationErrors()
    {
        var credentials = new { username = "", password = "" };
        using var response = await SendAsync(HttpMethod.Post, "/api/auth/login", credentials);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var body = await ReadJsonAsync<JsonDocument>(response);
        var errors = body.RootElement.GetProperty("errors");
        Assert.Equal(JsonValueKind.Array, errors.ValueKind);

        var fields = errors.EnumerateArray().Select(error => error.GetProperty("field").GetString());
        Assert.Equal(["password", "username"], fields.Order());
        Assert.All(errors.EnumerateArray(), error =>
            Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString())));
    }

    [Fact]
    public async Task MalformedLoginRequestsReturnProblemDetails()
    {
        await AssertRequestFailsAsync(HttpStatusCode.BadRequest, HttpMethod.Post, "/api/auth/login", new { username = Username });
        await AssertRequestFailsAsync(HttpStatusCode.BadRequest, HttpMethod.Post, "/api/auth/login", new { username = Username, password = 123 });
        using var malformed = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = new StringContent("{", Encoding.UTF8, "application/json") };
        using var invalidJson = await Client.SendAsync(malformed, TestCancellation);
        await AssertProblemAsync(invalidJson, HttpStatusCode.BadRequest);
        using var plain = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = new StringContent("username=test", Encoding.UTF8, "text/plain") };
        using var invalidType = await Client.SendAsync(plain, TestCancellation);
        await AssertProblemAsync(invalidType, HttpStatusCode.UnsupportedMediaType);
        var login = await LoginAsync();
        await AssertRequestFailsAsync(HttpStatusCode.BadRequest, HttpMethod.Put, "/api/auth/password", new { currentPassword = Password }, login.AccessToken);
    }

    [Fact]
    public async Task AccountSetupDoesNotResetAnExistingPassword()
    {
        await using var db = OpenDatabase();
        await AdministratorSetup.CreateAsync(db, AccountConfiguration("Different-Initial-Password"));
        Assert.Equal(1, await db.Administrators.CountAsync(TestCancellation));
        Assert.NotNull(await LoginAsync());
    }

    // Test równoczesnego logowania i zmiany hasła napisany z pomocą AI.
    [Fact]
    public async Task ConcurrentLoginsCannotLeaveOldPasswordSessionsAfterPasswordChange()
    {
        var login = await LoginAsync();
        var credentials = new { username = Username, password = Password };
        var logins = Enumerable.Range(0, 5)
            .Select(_ => SendAsync(HttpMethod.Post, "/api/auth/login", credentials))
            .ToArray();

        const string newPassword = "Concurrent-New-Password!";
        using var changed = await SendAsync(HttpMethod.Put, "/api/auth/password",
            new { currentPassword = Password, newPassword }, login.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        foreach (var attempt in await Task.WhenAll(logins))
        {
            using var response = attempt;
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized });
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var oldLogin = await ReadJsonAsync<LoginResponse>(response);
                await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/logout", token: oldLogin.AccessToken);
            }
        }

        await using var db = OpenDatabase();
        Assert.False(await db.AdminSessions.AnyAsync(TestCancellation));
        Assert.NotNull(await LoginAsync(newPassword));
    }

    [Fact]
    public async Task LoginRateLimitReturns429WithRetryAfter()
    {
        var invalidLogin = new { username = Username, password = "Wrong-Password" };
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await AssertRequestFailsAsync(HttpStatusCode.Unauthorized, HttpMethod.Post, "/api/auth/login", invalidLogin);
        }

        using var limited = await SendAsync(HttpMethod.Post, "/api/auth/login", new { username = Username, password = Password });
        await AssertProblemAsync(limited, HttpStatusCode.TooManyRequests);
        Assert.NotNull(limited.Headers.RetryAfter);
    }
}
