namespace SmartPalm.AgronomyService.Application.Ports;

public interface IRecommendationExplanationProvider
{
    Task<RecommendationExplanationText> GenerateAsync(RecommendationExplanationInput input, CancellationToken token);
}

public sealed record RecommendationExplanationInput(string Recommendation, ExplanationReportEvidence? Report);
public sealed record ExplanationReportEvidence(string Title, string Findings);
public sealed record RecommendationExplanationText(string WhatWasRecommended, string Why, string WhatIsUnclear,
    IReadOnlyList<string> QuestionsForAgronomist);

public sealed class RecommendationExplanationUnavailableException() : Exception("The recommendation explanation is unavailable.");
