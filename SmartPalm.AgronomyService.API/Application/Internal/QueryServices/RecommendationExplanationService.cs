using SmartPalm.AgronomyService.Application.DomainServices;
using SmartPalm.AgronomyService.Application.Ports;
using SmartPalm.AgronomyService.Domain.Model.ValueObjects;
using SmartPalm.AgronomyService.Domain.Repositories;

namespace SmartPalm.AgronomyService.Application.QueryServices;

public sealed class RecommendationExplanationService(IRecommendationRepository recommendations, ITechnicalReportRepository reports,
    AgronomyAuthorizationService authorization, IRecommendationExplanationProvider provider)
{
    private const int MaxFindingsLength = 2400;

    public async Task<RecommendationExplanationResult?> ExplainAsync(long growerId, long recommendationId, CancellationToken token, bool isAdministrator = false)
    {
        var recommendation = await recommendations.FindAsync(recommendationId, token);
        if (recommendation is not { Status: RecommendationStatus.Published, SectorId: long sectorId }) return null;

        try { await authorization.EnsureReadAccessAsync(growerId, isAdministrator ? "Administrator" : "PalmGrower", sectorId, token); }
        catch (UnauthorizedAccessException) { return null; }

        var sources = new List<RecommendationExplanationSource>
        {
            new("Recommendation", recommendation.Id, recommendation.PublishedAtUtc)
        };
        ExplanationReportEvidence? evidence = null;
        if (recommendation.ReportId is long reportId)
        {
            var report = await reports.FindAsync(reportId, token);
            // A report for this same sector has the same ownership boundary as the recommendation.
            if (report is { Status: ReportStatus.Published, Findings: { Length: > 0 and <= MaxFindingsLength } findings }
                && report.SectorId == sectorId)
            {
                evidence = new(report.Title, findings);
                sources.Add(new("TechnicalReport", report.Id, report.PublishedAtUtc));
            }
        }

        var text = await provider.GenerateAsync(new(recommendation.Content, evidence), token);
        var limitations = new List<string> { "Explicación generada por IA. No sustituye la recomendación original ni la orientación de tu agrónomo." };
        if (evidence is null) limitations.Add("No se consultó un informe de apoyo. La explicación usa solo el texto de la recomendación publicada.");
        return new(new(recommendation.Id, sectorId, recommendation.Content, recommendation.PublishedAtUtc), text, sources, limitations);
    }
}

public sealed record PublishedRecommendationText(long Id, long SectorId, string Content, DateTime? PublishedAtUtc);
public sealed record RecommendationExplanationSource(string Type, long Id, DateTime? PublishedAtUtc);
public sealed record RecommendationExplanationResult(PublishedRecommendationText Recommendation, RecommendationExplanationText Explanation,
    IReadOnlyList<RecommendationExplanationSource> Sources, IReadOnlyList<string> Limitations)
{
    public bool IsAiGenerated => true;
}
