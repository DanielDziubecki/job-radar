using JobRadar.Core.Digest;
using JobRadar.Core.Pipeline;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digests;

/// <summary>GET /digests/{id}: one digest; 404 when there is no such digest.</summary>
public sealed class DetailsModel(IDigestReader reader, IOptions<PipelineOptions> pipeline, IStringLocalizer<DigestPageModel> text) : DigestPageModel(reader, pipeline, text)
{
    /// <summary>The digest.</summary>
    public DigestView? Digest { get; private set; }

    /// <inheritdoc />
    public override DigestNav Nav => DigestNav.Archive;

    /// <summary>Reads digest <paramref name="id"/>.</summary>
    public async Task<IActionResult> OnGetAsync(long id, CancellationToken cancellationToken)
    {
        Digest = await Reader.FindAsync(id, cancellationToken);
        return Digest is null ? NotFound() : Page();
    }
}
