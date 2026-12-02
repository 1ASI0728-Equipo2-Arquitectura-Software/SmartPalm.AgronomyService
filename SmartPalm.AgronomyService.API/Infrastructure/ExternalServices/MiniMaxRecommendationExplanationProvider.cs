using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPalm.AgronomyService.Application.Ports;

namespace SmartPalm.AgronomyService.Infrastructure.ExternalServices;

public sealed class MiniMaxRecommendationExplanationProvider(HttpClient client, IConfiguration configuration,
    ILogger<MiniMaxRecommendationExplanationProvider> logger) : IRecommendationExplanationProvider
{
    private static readonly Uri Endpoint = new("https://api.minimax.io/v1/chat/completions");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 12
    };

    public async Task<RecommendationExplanationText> GenerateAsync(RecommendationExplanationInput input, CancellationToken token)
    {
        var key = configuration["MINIMAX_API_KEY"];
        if (string.IsNullOrWhiteSpace(key)) throw Unavailable("configuration-missing");
        using var stream = typeof(MiniMaxRecommendationExplanationProvider).Assembly.GetManifestResourceStream(
            "SmartPalm.AgronomyService.Skills.recommendation-explanation.SKILL.md") ?? throw Unavailable("instructions-missing");
        using var reader = new StreamReader(stream);
        var skill = await reader.ReadToEndAsync(token);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model = configuration["MINIMAX_MODEL"] ?? "MiniMax-M3.1-Flash",
            reasoning_effort = "low",
            reasoning_split = true,
            max_completion_tokens = 2048,
            messages = new[]
            {
                new { role = "system", content = skill },
                new { role = "user", content = JsonSerializer.Serialize(input, JsonOptions) }
            }
        });

        try
        {
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw Unavailable("upstream-http-failure");
            using var envelope = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token),
                new JsonDocumentOptions { MaxDepth = 24 }, token);
            var root = envelope.RootElement;
            var status = Property(root, "base_resp");
            if (status.ValueKind is not JsonValueKind.Undefined &&
                (Property(status, "status_code") is not { ValueKind: JsonValueKind.Number } code || !code.TryGetInt32(out var value) || value != 0))
                throw Unavailable("upstream-provider-failure");
            var choices = Property(root, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 || Text(choices[0], "finish_reason") != "stop")
                throw Unavailable("incomplete-response");
            var content = Text(Property(choices[0], "message"), "content");
            if (string.IsNullOrWhiteSpace(content)) throw Unavailable("empty-response");
            var result = JsonSerializer.Deserialize<RecommendationExplanationText>(content, JsonOptions);
            if (result is null || !Valid(result.WhatWasRecommended, 1400) || !Valid(result.Why, 1400) ||
                !Valid(result.WhatIsUnclear, 1400) || result.QuestionsForAgronomist is not { Count: <= 4 } questions ||
                questions.Any(question => !Valid(question, 300)))
                throw Unavailable("invalid-explanation");
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Unavailable("timeout"); }
        catch (HttpRequestException) { throw Unavailable("transport-failure"); }
        catch (IOException) { throw Unavailable("transport-failure"); }
        catch (JsonException) { throw Unavailable("invalid-json"); }
    }

    private RecommendationExplanationUnavailableException Unavailable(string reason)
    {
        logger.LogWarning("Recommendation explanation could not be generated. Reason={Reason}", reason);
        return new();
    }

    private static bool Valid(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit;
    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
}
