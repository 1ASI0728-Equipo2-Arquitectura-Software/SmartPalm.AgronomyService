using SmartPalm.AgronomyService.Domain.Repositories;
using SmartPalm.AgronomyService.Domain.Services;

namespace SmartPalm.AgronomyService.Application.DomainServices;

public class AgronomyAuthorizationService(IAgronomyProjectionRepository projections, AgronomyAccessPolicy policy)
{
    public async Task EnsureReadAccessAsync(long actorId, string? role, long sectorId, CancellationToken token)
    {
        if (role == "Administrator") return;
        var sector = await projections.FindSectorAsync(sectorId, token);
        if (sector is not null && actorId > 0)
        {
            if (role == "Agronomist" && await projections.HasActiveAffiliationAsync(actorId, sector.PlantationId, token)) return;
            if (role == "PalmGrower" && (await projections.FindPlantationAsync(sector.PlantationId, token))?.PalmGrowerId == actorId) return;
        }
        throw new UnauthorizedAccessException("Access to this sector is forbidden.");
    }

    public async Task EnsureAuthorAsync(long agronomistId, long? sectorId, CancellationToken token)
    {
        var user = await projections.FindUserAsync(agronomistId, token);
        policy.EnsureActiveAgronomist(user);
        if (sectorId is null) return;
        var isAdmin = string.Equals(user?.Role, "Administrator", StringComparison.OrdinalIgnoreCase);
        var sector = await projections.FindSectorAsync(sectorId.Value, token);
        var affiliated = sector is not null && (isAdmin || await projections.HasActiveAffiliationAsync(agronomistId, sector.PlantationId, token));
        policy.EnsureSectorAccess(sector, affiliated);
    }
}
