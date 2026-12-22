using JobRadar.Core.Digest;
using JobRadar.Core.Pipeline;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digests;

/// <summary>GET /digests: every digest, newest first, with only its date and offer count.</summary>
public sealed class IndexModel(IDigestReader reader, IOptions<PipelineOptions> pipeline, IStringLocalizer<DigestPageModel> text) : DigestPageModel(reader, pipeline, text)
{
    /// <summary>The digests, newest first.</summary>
    public IReadOnlyList<DigestSummary> Digests { get; private set; } = [];

    /// <inheritdoc />
    public override DigestNav Nav => DigestNav.Archive;

    /// <summary>Reads the archive.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Digests = await Reader.ListAsync(cancellationToken);
        return Page();
    }
}
