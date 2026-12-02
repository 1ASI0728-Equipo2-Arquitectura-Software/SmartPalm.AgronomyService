using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using SmartPalm.AgronomyService.Application.Ports;
using SmartPalm.AgronomyService.Application.QueryServices;
using Swashbuckle.AspNetCore.Annotations;

namespace SmartPalm.AgronomyService.Interfaces.REST.Controllers;

[ApiController, Route("api/v1/recommendations"), Authorize(Roles = "Administrator,PalmGrower")]
public sealed class RecommendationExplanationsController(RecommendationExplanationService explanations) : ControllerBase
{
    [HttpPost("{recommendationId:long}/explanation")]
    [SwaggerOperation(Summary = "Explain a published sector recommendation to its plantation owner without saving anything")]
    [ProducesResponseType<RecommendationExplanationResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> Generate(long recommendationId, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(User.FindFirst("sub")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var growerId) || growerId <= 0)
            return Forbid();
        if (HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            return BadRequest(new { message = "This endpoint does not accept a request body." });

        try
        {
            var result = await explanations.ExplainAsync(growerId, recommendationId, token, User.IsInRole("Administrator"));
            return result is null ? NotFound(new { message = "Published recommendation not found." }) : Ok(result);
        }
        catch (RecommendationExplanationUnavailableException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "The recommendation explanation is unavailable." });
        }
    }
}
