using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SmartPalm.AgronomyService.Application.DomainServices;
using SmartPalm.AgronomyService.Domain.Model.Aggregates;
using SmartPalm.AgronomyService.Domain.Model.Entities;
using SmartPalm.AgronomyService.Domain.Model.ValueObjects;
using SmartPalm.AgronomyService.Domain.Repositories;
using SmartPalm.AgronomyService.Domain.Services;
using SmartPalm.AgronomyService.Interfaces.REST.Controllers;
using SmartPalm.AgronomyService.Interfaces.REST.Resources;

namespace SmartPalm.AgronomyService.API.Tests.Domain;

public class AgronomyAuthorizationControllerTests
{
    [Theory]
    [InlineData("sector")]
    [InlineData("general")]
    [InlineData("report")]
    public async Task Create_RejectsSpoofedAuthorBeforeCommands(string route)
    {
        var (recommendations, reports) = Controllers("Agronomist", 7, false, 7);
        var result = route switch
        {
            "sector" => await recommendations.CreateSectorRecommendation(1, new(8, "content"), default),
            "general" => await recommendations.CreateGeneralRecommendation(new(8, "content"), default),
            _ => await reports.CreateReport(1, new(8, "title", "content", null, null), default)
        };
        Assert.IsType<ForbidResult>(result);
    }

    [Theory]
    [InlineData("Administrator", 7, false, 8, true)]
    [InlineData("Agronomist", 7, true, 8, true)]
    [InlineData("Agronomist", 7, false, 8, false)]
    [InlineData("PalmGrower", 7, false, 7, true)]
    [InlineData("PalmGrower", 7, false, 8, false)]
    public async Task SectorReads_EnforceRoleAndPlantationAccess(string role, long actor, bool affiliated, long owner, bool allowed)
    {
        var (recommendations, reports) = Controllers(role, actor, affiliated, owner);
        async Task Check(Func<Task<IActionResult>> call)
        {
            if (allowed) Assert.IsType<OkObjectResult>(await call());
            else await Assert.ThrowsAsync<UnauthorizedAccessException>(call);
        }
        await Check(() => recommendations.ListSectorRecommendations(1, null, null, default));
        await Check(() => reports.ListSectorReports(1, default));
        await Check(() => recommendations.GetRecommendationById(1, default));
        await Check(() => recommendations.ListReportRecommendations(1, default));
        await Check(() => reports.GetReportById(1, default));
    }

    [Theory]
    [InlineData("recommendation")]
    [InlineData("approval")]
    [InlineData("recommendation-publication")]
    [InlineData("report")]
    [InlineData("report-publication")]
    public async Task Patch_RejectsUnauthorizedCallerBeforeCommands(string route)
    {
        var (recommendations, reports) = Controllers("Agronomist", 7, false, 8);
        async Task<IActionResult> Call() => route switch
        {
            "recommendation" => await recommendations.UpdateRecommendationContent(1, new("new"), default),
            "approval" => await recommendations.ApproveRecommendation(1, default),
            "recommendation-publication" => await recommendations.PublishRecommendation(1, default),
            "report" => await reports.UpdateReportContent(1, new("title", "new", null), default),
            _ => await reports.PublishReport(1, default)
        };
        try { Assert.IsType<ForbidResult>(await Call()); }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task GeneralRecommendations_RemainReadable()
    {
        var (controller, _) = Controllers("PalmGrower", 7, false, 8, general: true);
        Assert.IsType<OkObjectResult>(await controller.ListGeneralRecommendations(null, null, default));
        Assert.IsType<OkObjectResult>(await controller.GetRecommendationById(1, default));
    }

    private static (RecommendationsController, ReportsController) Controllers(string role, long actor, bool affiliated, long owner, bool general = false)
    {
        var projections = Stub<IAgronomyProjectionRepository>.Create((method, _) => method.Name switch
        {
            "FindSectorAsync" => Task.FromResult<SectorProjection?>(new() { SectorId = 1, PlantationId = 2 }),
            "FindPlantationAsync" => Task.FromResult<PlantationProjection?>(new() { PlantationId = 2, PalmGrowerId = owner }),
            "HasActiveAffiliationAsync" => Task.FromResult(affiliated),
            "FindUserAsync" => Task.FromResult<UserProjection?>(new() { UserId = actor, Role = "Agronomist", HasActiveSubscription = true }),
            _ => throw new NotSupportedException(method.Name)
        });
        var authorization = new AgronomyAuthorizationService(projections, new AgronomyAccessPolicy());
        var recommendationQueries = Stub<IRecommendationQueryService>.Create((method, _) => method.ReturnType == typeof(Task<IReadOnlyList<Recommendation>>) ? Task.FromResult<IReadOnlyList<Recommendation>>([]) : Task.FromResult<Recommendation?>(new Recommendation(general ? null : 1, 8, "content", general ? RecommendationType.General : RecommendationType.SectorSpecific)));
        var reportQueries = Stub<IReportQueryService>.Create((method, _) => method.ReturnType == typeof(Task<IReadOnlyList<TechnicalReport>>) ? Task.FromResult<IReadOnlyList<TechnicalReport>>([]) : Task.FromResult<TechnicalReport?>(new TechnicalReport(8, 1, "title", "content", null, null)));
        var recommendationCommands = Stub<IRecommendationCommandService>.Create((_, _) => throw new InvalidOperationException("Command invoked"));
        var reportCommands = Stub<IReportCommandService>.Create((_, _) => throw new InvalidOperationException("Command invoked"));
        object Resolve(Type type) => type == typeof(IRecommendationCommandService) ? recommendationCommands : type == typeof(IRecommendationQueryService) ? recommendationQueries : type == typeof(IReportCommandService) ? reportCommands : type == typeof(IReportQueryService) ? reportQueries : type == typeof(AgronomyAuthorizationService) ? authorization : throw new NotSupportedException(type.Name);
        T Make<T>() where T : ControllerBase
        {
            var constructor = typeof(T).GetConstructors().Single();
            var controller = (T)constructor.Invoke(constructor.GetParameters().Select(p => Resolve(p.ParameterType)).ToArray());
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", actor.ToString()), new Claim(ClaimTypes.Role, role)], "test")) } };
            return controller;
        }
        return (Make<RecommendationsController>(), Make<ReportsController>());
    }

    public class Stub<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> handler = null!;
        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var value = DispatchProxy.Create<T, Stub<T>>();
            ((Stub<T>)(object)value).handler = handler;
            return value;
        }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => handler(targetMethod!, args);
    }
}
