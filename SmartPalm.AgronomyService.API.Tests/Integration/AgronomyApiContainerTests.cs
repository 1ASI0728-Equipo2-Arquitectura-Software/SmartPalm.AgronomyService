using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartPalm.AgronomyService.Application.Ports;
using SmartPalm.AgronomyService.Domain.Services;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace SmartPalm.AgronomyService.API.Tests.Integration;

public class AgronomyApiContainerTests : IAsyncLifetime
{
    private const string JwtKey = "agronomy-tests-signing-key-with-at-least-32-characters";
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("smartpalm_agronomy").WithUsername("smartpalm_agronomy").WithPassword("tests").Build();
    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();
    public async Task InitializeAsync() => await Task.WhenAll(_postgres.StartAsync(), _rabbit.StartAsync());
    public async Task DisposeAsync() => await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbit.DisposeAsync().AsTask());

    [DockerRequiredFact, Trait("Category", "Integration")]
    public async Task ProjectionEvents_EnableRecommendationApprovalAndPublication()
    {
        using var factory = CreateFactory(); using var client = factory.CreateClient();
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(); await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        var userMessage = Guid.NewGuid();
        await PublishUntilAsync(channel, "smartpalm.identity.user-created.v1", userMessage, new { eventType = "smartpalm.identity.user-created.v1", payload = new { userId = 7, username = "agronomist", email = "a@test.local", fullName = "Test Agronomist", role = "Agronomist", occurredAtUtc = DateTime.UtcNow } }, "SELECT COUNT(*) FROM agronomy.user_projections", 1);
        await PublishUntilAsync(channel, "smartpalm.identity.user-created.v1", userMessage, new { userId = 7, username = "agronomist", email = "a@test.local", fullName = "Test Agronomist", role = "Agronomist", occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.inbox_messages", 1);
        await PublishUntilAsync(channel, "smartpalm.identity.subscription-activated.v1", Guid.NewGuid(), new { subscriptionId = 2, userId = 7, planType = "Premium", startDate = DateTime.UtcNow, endDate = DateTime.UtcNow.AddMonths(1), occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.user_projections WHERE has_active_subscription", 1);
        await PublishUntilAsync(channel, "crop.plantation-created.v1", Guid.NewGuid(), new { plantationId = 20L, palmGrowerId = 3L, name = "Palm Estate", hectares = 12m, occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.plantation_projections", 1);
        await PublishUntilAsync(channel, "crop.sector-assigned.v1", Guid.NewGuid(), new { sectorId = 30L, plantationId = 20L, deviceMacAddress = "DEVICE-1", name = "North", occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.sector_projections", 1);
        await PublishUntilAsync(channel, "crop.agronomist-affiliated.v1", Guid.NewGuid(), new { affiliationId = 40L, agronomistId = 7L, plantationId = 20L, occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.agronomist_affiliation_projections WHERE active", 1);

        Assert.Equal(5, await ScalarAsync("SELECT COUNT(*) FROM agronomy.inbox_messages"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(7, "Agronomist"));
        var create = await client.PostAsync("/api/v1/sectors/30/recommendations", Json(new { agronomistId = 7, content = "Increase irrigation frequency", reportId = (long?)null }));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode); var payload = JsonDocument.Parse(await create.Content.ReadAsStringAsync()); var id = payload.RootElement.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{id}/approval", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{id}/publication", null)).StatusCode);
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM agronomy.outbox_messages WHERE event_type = 'agronomy.recommendation-published.v1'"));
        var publishedEvent = JsonDocument.Parse(await TextAsync("SELECT content FROM agronomy.outbox_messages WHERE event_type = 'agronomy.recommendation-published.v1' LIMIT 1"));
        Assert.Equal(id, publishedEvent.RootElement.GetProperty("recommendationId").GetInt64());
        Assert.Equal("SectorSpecific", publishedEvent.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, publishedEvent.RootElement.GetProperty("version").GetInt32());
    }

    [DockerRequiredFact, Trait("Category", "Integration")]
    public async Task Recommendations_WithoutJwt_ReturnUnauthorized()
    { using var factory = CreateFactory(); using var client = factory.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/recommendations/general")).StatusCode); }

    [DockerRequiredFact, Trait("Category", "Integration")]
    public async Task Diagnosis_RequiresAnAuthorizedAgronomistAndSummarizesReadings()
    {
        using var factory = CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDiagnosisProvider>();
            services.AddSingleton<IDiagnosisProvider, FakeDiagnosisProvider>();
        }));
        using var client = factory.CreateClient();
        var from = DateTimeOffset.UtcNow.AddHours(-2);
        var payload = new { from, to = from.AddHours(1), readings = new[] { new { variable = "temperature", value = 27.0, unit = "C", measuredAt = from.AddMinutes(10) } } };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/sectors/30/recommendations/diagnosis", Json(payload))).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(7, "PalmGrower"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/sectors/30/recommendations/diagnosis", Json(payload))).StatusCode);
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(); await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        await PublishUntilAsync(channel, "smartpalm.identity.user-created.v1", Guid.NewGuid(), new { userId = 7, role = "Agronomist", occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.user_projections", 1);
        await PublishUntilAsync(channel, "smartpalm.identity.subscription-activated.v1", Guid.NewGuid(), new { userId = 7, occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.user_projections WHERE has_active_subscription", 1);
        await PublishUntilAsync(channel, "crop.plantation-created.v1", Guid.NewGuid(), new { plantationId = 20L, palmGrowerId = 3L, name = "Palm Estate", occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.plantation_projections", 1);
        await PublishUntilAsync(channel, "crop.sector-assigned.v1", Guid.NewGuid(), new { sectorId = 30L, plantationId = 20L, name = "North", occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.sector_projections", 1);
        await PublishUntilAsync(channel, "crop.agronomist-affiliated.v1", Guid.NewGuid(), new { affiliationId = 40L, agronomistId = 7L, plantationId = 20L, occurredAtUtc = DateTime.UtcNow }, "SELECT COUNT(*) FROM agronomy.agronomist_affiliation_projections WHERE active", 1);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(7, "Agronomist"));
        var response = await client.PostAsync("/api/v1/sectors/30/recommendations/diagnosis", Json(payload));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Test diagnosis", body.RootElement.GetProperty("diagnosis").GetString());
        Assert.Equal(27, body.RootElement.GetProperty("summary").GetProperty("metrics")[0].GetProperty("average").GetDouble());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/v1/sectors/30/recommendations/diagnosis", Json(new { from, to = from.AddHours(1), readings = Array.Empty<object>() }))).StatusCode);
    }

    [DockerRequiredFact, Trait("Category", "Integration")]
    public async Task Explanation_UsesOnlyOwnedPublishedEvidenceAndDoesNotWrite()
    {
        var upstream = new ExplanationUpstream();
        using var factory = CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("MINIMAX_API_KEY", "fixture-key");
            builder.ConfigureTestServices(services => services.AddHttpClient("recommendation-explanation")
                .ConfigurePrimaryHttpMessageHandler(() => upstream));
        });
        using var client = factory.CreateClient();
        await using var connection = await new ConnectionFactory { Uri = new Uri(_rabbit.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync("smartpalm.events", ExchangeType.Topic, true, false);
        async Task Seed(string type, object payload, string table, long count = 1) =>
            await PublishUntilAsync(channel, type, Guid.NewGuid(), payload, $"SELECT COUNT(*) FROM agronomy.{table}", count);
        await Seed("smartpalm.identity.user-created.v1", new { userId = 7, role = "Agronomist" }, "user_projections");
        await PublishUntilAsync(channel, "smartpalm.identity.subscription-activated.v1", Guid.NewGuid(), new { userId = 7 }, "SELECT COUNT(*) FROM agronomy.user_projections WHERE has_active_subscription", 1);
        await Seed("crop.plantation-created.v1", new { plantationId = 20L, palmGrowerId = 3L, name = "Estate" }, "plantation_projections");
        await Seed("crop.sector-assigned.v1", new { sectorId = 30L, plantationId = 20L, name = "North" }, "sector_projections");
        await Seed("crop.sector-assigned.v1", new { sectorId = 31L, plantationId = 20L, name = "South" }, "sector_projections", 2);
        await Seed("crop.agronomist-affiliated.v1", new { affiliationId = 40L, agronomistId = 7L, plantationId = 20L }, "agronomist_affiliation_projections");

        const string original = "Revise si hay fugas visibles y comunique lo encontrado antes de ajustar la programación.";
        SignIn(7, "Agronomist");
        var report = await Create("/api/v1/sectors/30/reports", new { agronomistId = 7, title = "North visit", content = "Visit evidence", findings = "VISIBLE-EVIDENCE" });
        var unrelated = await Create("/api/v1/sectors/31/reports", new { agronomistId = 7, title = "South visit", content = "Other evidence", findings = "UNRELATED-EVIDENCE" });
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/reports/{unrelated}/publication", null)).StatusCode);
        var id = await Create("/api/v1/sectors/30/recommendations", new { agronomistId = 7, content = original, reportId = report });
        var otherSectorLink = await Create("/api/v1/sectors/30/recommendations", new { agronomistId = 7, content = original, reportId = unrelated });
        var general = await Create("/api/v1/recommendations/general", new { agronomistId = 7, content = original });
        var path = $"/api/v1/recommendations/{id}/explanation";
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(path, null)).StatusCode);
        SignIn(7, "Agronomist");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null)).StatusCode);
        SignIn(3, "PalmGrower");
        await Rejected(path);
        SignIn(7, "Agronomist");
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{id}/approval", null)).StatusCode);
        SignIn(3, "PalmGrower");
        await Rejected(path);
        SignIn(7, "Agronomist");
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{id}/publication", null)).StatusCode);
        foreach (var item in new[] { otherSectorLink, general })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{item}/approval", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/recommendations/{item}/publication", null)).StatusCode);
        }
        SignIn(6, "PalmGrower");
        await Rejected(path);
        SignIn(3, "PalmGrower");
        await Rejected($"/api/v1/recommendations/{general}/explanation");
        await Rejected("/api/v1/recommendations/999999/explanation");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, Json(new { prompt = "Untrusted override" }))).StatusCode);
        Assert.Empty(upstream.Prompts);

        var itemPath = $"/api/v1/recommendations/{id}";
        var reportPath = $"/api/v1/reports/{report}";
        var originalSnapshot = await client.GetStringAsync(itemPath);
        var draftReportSnapshot = await client.GetStringAsync(reportPath);
        await Explain(path, false);
        Assert.DoesNotContain("VISIBLE-EVIDENCE", upstream.Prompts[^1]);
        Assert.Equal(draftReportSnapshot, await client.GetStringAsync(reportPath));
        await Explain($"/api/v1/recommendations/{otherSectorLink}/explanation", false);
        Assert.DoesNotContain("UNRELATED-EVIDENCE", upstream.Prompts[^1]);
        SignIn(7, "Agronomist");
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync($"/api/v1/reports/{report}/publication", null)).StatusCode);
        SignIn(3, "PalmGrower");
        var reportSnapshot = await client.GetStringAsync(reportPath);
        await Explain(path, true);
        Assert.Contains("VISIBLE-EVIDENCE", upstream.Prompts[^1]);
        Assert.Contains("recommendation-explanation", upstream.Instructions);
        Assert.DoesNotContain("fixture-key", upstream.Prompts[^1]);
        Assert.DoesNotContain("integration-user", upstream.Prompts[^1]);
        upstream.Invalid = true;
        var invalid = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.BadGateway, invalid.StatusCode);
        Assert.DoesNotContain("UNSUPPORTED-ACTION", await invalid.Content.ReadAsStringAsync());
        Assert.Equal(4, upstream.Prompts.Count);
        Assert.Equal(originalSnapshot, await client.GetStringAsync(itemPath));
        Assert.Equal(reportSnapshot, await client.GetStringAsync(reportPath));

        void SignIn(long user, string role) => client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(user, role));
        async Task Rejected(string route)
        {
            var response = await client.PostAsync(route, null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("Published recommendation not found.", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        }
        async Task<long> Create(string route, object body)
        {
            var response = await client.PostAsync(route, Json(body));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        }
        async Task Explain(string route, bool hasReport)
        {
            var response = await client.PostAsync(route, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var draft = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(draft.GetProperty("isAiGenerated").GetBoolean());
            Assert.Equal(original, draft.GetProperty("recommendation").GetProperty("content").GetString());
            Assert.Equal(hasReport ? 2 : 1, draft.GetProperty("sources").GetArrayLength());
            Assert.Equal("Recommendation", draft.GetProperty("sources")[0].GetProperty("type").GetString());
            if (hasReport) Assert.Equal(report, draft.GetProperty("sources")[1].GetProperty("id").GetInt64());
            else Assert.Contains("No se consultó un informe", draft.GetProperty("limitations")[1].GetString());
            var text = draft.GetProperty("explanation");
            Assert.Contains("fugas visibles", text.GetProperty("whatWasRecommended").GetString());
            Assert.Contains("sin concluir", text.GetProperty("why").GetString());
            Assert.Contains("no indica cuándo", text.GetProperty("whatIsUnclear").GetString());
            Assert.Single(text.GetProperty("questionsForAgronomist").EnumerateArray());
        }
    }

    private sealed class ExplanationUpstream : HttpMessageHandler
    {
        public List<string> Prompts { get; } = [];
        public string Instructions { get; private set; } = "";
        public bool Invalid { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.minimax.io/v1/chat/completions", request.RequestUri?.AbsoluteUri);
            Assert.Equal("fixture-key", request.Headers.Authorization?.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var messages = body.RootElement.GetProperty("messages");
            Instructions = messages[0].GetProperty("content").GetString()!;
            Prompts.Add(messages[1].GetProperty("content").GetString()!);
            var content = Invalid ? """{"additionalAction":"UNSUPPORTED-ACTION"}""" : """
                {"whatWasRecommended":"Revisa si hay fugas visibles y comunica lo observado antes de hacer ajustes.","why":"La revisión aporta un punto de partida sin concluir que haya una fuga.","whatIsUnclear":"La recomendación no indica cuándo hacer la revisión.","questionsForAgronomist":["¿Cuándo conviene revisarlo?"]}
                """;
            return new(HttpStatusCode.OK) { Content = Json(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } }) };
        }
    }

    private sealed class FakeDiagnosisProvider : IDiagnosisProvider
    {
        public Task<string> GenerateAsync(DiagnosisSummary summary, CancellationToken cancellationToken) => Task.FromResult("Test diagnosis");
    }

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing"); builder.UseSetting("ConnectionStrings:AgronomyDatabase", _postgres.GetConnectionString());
        builder.UseSetting("Jwt:Issuer", "smartpalm.identity.tests"); builder.UseSetting("Jwt:Audience", "smartpalm.clients.tests"); builder.UseSetting("Jwt:Key", JwtKey);
        builder.UseSetting("RabbitMq:Enabled", "true"); builder.UseSetting("RabbitMq:Uri", _rabbit.GetConnectionString()); builder.UseSetting("RabbitMq:Queue", $"smartpalm.agronomy.tests.{Guid.NewGuid():N}");
    });
    private async Task PublishUntilAsync(IChannel channel, string type, Guid id, object payload, string sql, long expected)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await channel.BasicPublishAsync("smartpalm.events", type, false, new BasicProperties { Persistent = true, MessageId = id.ToString(), Type = type, ContentType = "application/json" }, body);
            await Task.Delay(500); if (await ScalarAsync(sql) >= expected) return;
        }
        Assert.Fail($"Event {type} was not processed.");
    }
    private async Task<long> ScalarAsync(string sql)
    { await using var connection = new NpgsqlConnection(_postgres.GetConnectionString()); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection); return Convert.ToInt64(await command.ExecuteScalarAsync()); }
    private async Task<string> TextAsync(string sql)
    { await using var connection = new NpgsqlConnection(_postgres.GetConnectionString()); await connection.OpenAsync(); await using var command = new NpgsqlCommand(sql, connection); return Convert.ToString(await command.ExecuteScalarAsync()) ?? throw new InvalidOperationException("Expected text result."); }
    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json");
    private static string CreateToken(long userId, string role)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken("smartpalm.identity.tests", "smartpalm.clients.tests", [new Claim("sub", userId.ToString()), new Claim("name", "integration-user"), new Claim("role", role)], expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
