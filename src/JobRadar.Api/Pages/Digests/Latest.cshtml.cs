using JobRadar.Core.Digest;
using JobRadar.Core.Pipeline;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace JobRadar.Api.Pages.Digests;

/// <summary>GET /digests/latest: the newest digest, or the empty state when none was published.</summary>
public sealed class LatestModel(IDigestReader reader, IOptions<PipelineOptions> pipeline, IStringLocalizer<DigestPageModel> text) : DigestPageModel(reader, pipeline, text)
{
    /// <summary>The newest digest, or null.</summary>
    public DigestView? Digest { get; private set; }

    /// <inheritdoc />
    public override DigestNav Nav => DigestNav.Latest;

    /// <summary>Reads the newest digest.</summary>
    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Digest = await Reader.LatestAsync(cancellationToken);
        return Page();
    }
}
