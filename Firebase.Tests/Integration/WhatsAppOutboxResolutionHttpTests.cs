using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Firebase.Controllers;
using Firebase.Models.WhatsApp;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Firebase.Tests.Integration;

public class WhatsAppOutboxResolutionHttpTests
{
    [LocalFirestoreFact]
    public async Task ResolutionRequiresAdministratorCsrfAndClaimAndClosesWithoutResend()
    {
        foreach (var interactive in new[] { false, true })
        foreach (var failed in new[] { false, true })
        {
            var db = new FirestoreDbBuilder { ProjectId = "demo-lava-" + Guid.NewGuid().ToString("N")[..16], EmulatorDetection = EmulatorDetection.EmulatorOnly }.Build();
            var now = DateTime.UtcNow;
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "one", "p");
            await WhatsAppWebhookInbox.RegisterScoped(db, "a", "s", "two", "p");
            var lease = (await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "one", now, now.AddMinutes(1)))!;
            await db.RunTransactionAsync(async tx =>
            {
                if (interactive)
                {
                    var payload = WhatsAppOutboxPersistence.PreparedInteractivePayload.Buttons(new WhatsAppInteractiveMessage
                    {
                        To = "s", Interactive = new WhatsAppInteractive
                        {
                            Type = "button", Body = new WhatsAppInteractiveBody { Text = "body" },
                            Action = new WhatsAppInteractiveAction { Buttons = new() { new WhatsAppButton { Reply = new WhatsAppReply { Id = "id", Title = "button" } } } }
                        }
                    });
                    var plan = (await WhatsAppWebhookInbox.ReadScopedInteractiveResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now, payload))!;
                    WhatsAppWebhookInbox.StageScopedInteractiveResponseCompletion(tx, plan);
                }
                else
                {
                    var plan = (await WhatsAppWebhookInbox.ReadScopedResponseCompletion(db, tx, "a", "s", "one", lease.Token, lease.Generation, now, "reply"))!;
                    WhatsAppWebhookInbox.StageScopedResponseCompletion(tx, plan);
                }
                return true;
            });
            var outgoing = (interactive
                ? await WhatsAppOutboxPersistence.ClaimInteractive(db, "a", "one", 0, now, now.AddMinutes(1))
                : await WhatsAppOutboxPersistence.Claim(db, "a", "one", 0, now, now.AddMinutes(1)))!;
            Assert.True(interactive
                ? await WhatsAppOutboxPersistence.BeginSendInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, now)
                : await WhatsAppOutboxPersistence.BeginSend(db, "a", "one", 0, outgoing.Token, outgoing.Generation, now));
            if (failed) Assert.True(interactive
                ? await WhatsAppOutboxPersistence.MarkFailedInteractive(db, "a", "one", 0, outgoing.Token, outgoing.Generation, now, WhatsAppOutboxPersistence.Failure.Permanent)
                : await WhatsAppOutboxPersistence.MarkFailed(db, "a", "one", 0, outgoing.Token, outgoing.Generation, now, WhatsAppOutboxPersistence.Failure.Permanent));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddControllersWithViews().AddApplicationPart(typeof(VehicleCatalogueReviewController).Assembly);
            builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton(db);
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllerRoute("default", "{controller}/{action}/{id?}");
            app.MapGet("/test-token", (HttpContext context, IAntiforgery antiforgery) => antiforgery.GetAndStoreTokens(context).RequestToken!);
            await app.StartAsync();
            try
            {
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false };
                using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
                const string path = "/WhatsAppOutboxResolution/Resolve";
                async Task<List<DocumentSnapshot>> Snapshot()
                {
                    var result = new List<DocumentSnapshot>();
                    foreach (var name in new[] { "whatsapp_inbox_scoped", "whatsapp_inbox_conversations", "whatsapp_outbox", "whatsapp_outbox_resolutions", "whatsapp_sessions" })
                        result.AddRange((await db.Collection(name).GetSnapshotAsync()).Documents);
                    return result;
                }
                async Task Unchanged(List<DocumentSnapshot> before)
                {
                    var after = await Snapshot();
                    Assert.Equal(before.Count, after.Count);
                    foreach (var item in before)
                    {
                        var current = Assert.Single(after, x => x.Reference.Path == item.Reference.Path);
                        Assert.Equal(item.UpdateTime, current.UpdateTime);
                        Assert.Equal(item.ToDictionary(), current.ToDictionary());
                    }
                }
                async Task<HttpResponseMessage> Post(string? role, string? token, string generation = "1", bool claim = true)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, path);
                    if (role != null) request.Headers.Add("X-Test-Role", role);
                    if (!claim) request.Headers.Add("X-Test-No-Claim", "yes");
                    var form = new Dictionary<string, string> { ["account"] = "a", ["sender"] = "s", ["eventId"] = "one", ["expectedGeneration"] = generation, ["evidenceReference"] = "evidence" };
                    if (token != null) form["__RequestVerificationToken"] = token;
                    request.Content = new FormUrlEncodedContent(form);
                    return await client.SendAsync(request);
                }
                var before = await Snapshot();
                Assert.Equal(HttpStatusCode.Unauthorized, (await Post(null, null)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await Post("Operador", null)).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await Post("Administrador", null)).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await Post("Administrador", "invalid")).StatusCode);
                await Unchanged(before);
                client.DefaultRequestHeaders.Add("X-Test-Role", "Administrador");
                var token = await client.GetStringAsync("/test-token");
                client.DefaultRequestHeaders.Remove("X-Test-Role");
                Assert.Equal(HttpStatusCode.BadRequest, (await Post("Administrador", token, "invalid")).StatusCode);
                client.DefaultRequestHeaders.Add("X-Test-Role", "Administrador");
                client.DefaultRequestHeaders.Add("X-Test-No-Claim", "yes");
                var noClaimToken = await client.GetStringAsync("/test-token");
                client.DefaultRequestHeaders.Remove("X-Test-Role");
                client.DefaultRequestHeaders.Remove("X-Test-No-Claim");
                Assert.Equal(HttpStatusCode.Forbidden, (await Post("Administrador", noClaimToken, outgoing.Generation.ToString(), false)).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await Post("Administrador", token, (outgoing.Generation + 1).ToString())).StatusCode);
                await Unchanged(before);
                var outbox = Assert.Single(before, x => x.Reference.Parent.Id == "whatsapp_outbox");
                Assert.Equal(HttpStatusCode.OK, (await Post("Administrador", token, outgoing.Generation.ToString())).StatusCode);
                var audit = Assert.Single((await db.Collection("whatsapp_outbox_resolutions").GetSnapshotAsync()).Documents);
                Assert.Equal("integration-test", audit.GetValue<string>("ActorId"));
                Assert.Equal("evidence", audit.GetValue<string>("EvidenceReference"));
                Assert.Equal("ClosedWithoutResend", audit.GetValue<string>("Disposition"));
                var currentOutbox = await outbox.Reference.GetSnapshotAsync();
                Assert.Equal(outbox.UpdateTime, currentOutbox.UpdateTime);
                Assert.Equal(outbox.ToDictionary(), currentOutbox.ToDictionary());
                Assert.NotNull(await WhatsAppWebhookInbox.ClaimScoped(db, "a", "s", "two", now, now.AddMinutes(1)));
                var calls = 0;
                var result = interactive
                    ? await new WhatsAppInteractiveOutboxDispatcher(db, "a", (to, json, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1)).Dispatch("a", "one", 0)
                    : await new WhatsAppOutboxDispatcher(db, "a", (to, text, ct) => { calls++; return Task.FromResult(true); }, TimeSpan.FromMinutes(1)).Dispatch("a", "one", 0);
                Assert.Equal(WhatsAppOutboxDispatcher.Result.PendingNotClaimed, result);
                Assert.Equal(0, calls);
            }
            finally { await app.StopAsync(); }
        }
    }

    private sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.Role, role.ToString()) };
            if (!Request.Headers.ContainsKey("X-Test-No-Claim")) claims.Add(new Claim(ClaimTypes.NameIdentifier, "integration-test"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }
}
