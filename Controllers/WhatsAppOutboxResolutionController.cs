using System.Security.Claims;
using Firebase.Services;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Firebase.Controllers;

[Authorize(Roles = "Administrador")]
public sealed class WhatsAppOutboxResolutionController : Controller
{
    private readonly FirestoreDb _db;
    public WhatsAppOutboxResolutionController(FirestoreDb db) => _db = db;

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resolve([FromForm] string account, [FromForm] string sender, [FromForm] string eventId,
        [FromForm] long expectedGeneration, [FromForm] string evidenceReference)
    {
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return Forbid();
        if (!ModelState.IsValid) return BadRequest();
        var now = DateTime.UtcNow;
        try
        {
            return await WhatsAppWebhookInbox.ResolveScopedResponse(_db, account, sender, eventId, expectedGeneration, actorId, evidenceReference, now)
                ? Ok() : Conflict();
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }
    }
}
