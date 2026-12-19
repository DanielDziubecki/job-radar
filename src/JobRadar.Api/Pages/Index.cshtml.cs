using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace JobRadar.Api.Pages;

/// <summary>GET /: the post-sign-in landing, which sends the owner to the latest digest.</summary>
public sealed class IndexModel : PageModel
{
    /// <summary>Redirects (302) to /digests/latest.</summary>
    public IActionResult OnGet() => Redirect("/digests/latest");
}
