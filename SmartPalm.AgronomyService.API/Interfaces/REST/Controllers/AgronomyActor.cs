using System.Security.Claims;
using SmartPalm.AgronomyService.Application.DomainServices;

namespace SmartPalm.AgronomyService.Interfaces.REST.Controllers;

internal sealed class AgronomyActor(ClaimsPrincipal user, AgronomyAuthorizationService authorization)
{
    private bool IsAdmin => user.IsInRole("Administrator") || user.HasClaim(ClaimTypes.Role, "Administrator") || user.HasClaim("role", "Administrator");
    private long Id => long.TryParse(user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) && id > 0 ? id : 0;
    private string? Role => user.FindFirst(ClaimTypes.Role)?.Value ?? user.FindFirst("role")?.Value;
    public bool CanCreate(long authorId) => IsAdmin || (Id > 0 && Id == authorId);
    public Task EnsureReadAsync(long sectorId, CancellationToken token) => authorization.EnsureReadAccessAsync(Id, IsAdmin ? "Administrator" : Role, sectorId, token);
    public async Task<bool> CanEditAsync(long authorId, long? sectorId, bool requireAuthor, CancellationToken token)
    {
        if (IsAdmin) return true;
        if (Id == 0 || (requireAuthor && Id != authorId)) return false;
        try { await authorization.EnsureAuthorAsync(Id, sectorId, token); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return false; }
    }
}
