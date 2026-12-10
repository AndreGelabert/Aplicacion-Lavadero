using System.Net;
using System.Security.Claims;
using Firebase.Models;
using Firebase.Security;
using Firebase.Services;
using Firebase.Tests.Integration;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Firebase.Tests.Security;

public sealed class PermissionLiveRefreshHttpTests
{
    [LocalFirestoreFact]
    public async Task CambioDePermisosDelRolImpactaEnVivoSinReLogin()
    {
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-live-perm-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = EmulatorDetection.EmulatorOnly
        }.Build();

        const string rolId = "rol-operador";
        const string rolNombre = "Operador";
        await db.Collection("roles").Document(rolId).SetAsync(new Rol
        {
            Id = rolId,
            Nombre = rolNombre,
            Estado = "Activo",
            Permisos = new List<string> { "Reportes.Consultar" }
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<RolService>();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Events = new CookieAuthenticationEvents
                {
                    OnValidatePrincipal = async context =>
                    {
                        var identity = context.Principal?.Identities.FirstOrDefault(
                            current => current.IsAuthenticated && current.AuthenticationType == CookieAuthenticationDefaults.AuthenticationScheme);
                        var role = identity?.FindFirst(ClaimTypes.Role)?.Value;
                        if (identity == null || string.IsNullOrWhiteSpace(role))
                            return;

                        var rolService = context.HttpContext.RequestServices.GetRequiredService<RolService>();
                        var permisosVigentes = await rolService.ObtenerPermisosRolAsync(role);
                        if (!PermissionClaims.RefreshRoleAndPermissions(identity, role, permisosVigentes))
                            return;

                        context.ReplacePrincipal(context.Principal!);
                        context.ShouldRenew = true;
                    },
                    OnRedirectToAccessDenied = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    }
                };
            });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapPost("/test-login", async (HttpContext ctx, RolService rolService) =>
        {
            var permisos = await rolService.ObtenerPermisosRolAsync(rolNombre);
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, "u1"),
                new(ClaimTypes.Role, rolNombre)
            };
            claims.AddRange(permisos.Select(p => new Claim(PermisoClaim.Tipo, p)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
            return Results.Ok();
        });

        app.MapGet("/test-reportes", [Permiso("Reportes.Consultar")] () => Results.Ok("ok"));

        await app.StartAsync();
        try
        {
            var baseUri = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() })
            {
                BaseAddress = baseUri
            };

            var loginResponse = await client.PostAsync("/test-login", null);
            Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);

            var initialAccess = await client.GetAsync("/test-reportes");
            Assert.Equal(HttpStatusCode.OK, initialAccess.StatusCode);

            var rolService = app.Services.GetRequiredService<RolService>();
            await rolService.ActualizarRol(new Rol
            {
                Id = rolId,
                Nombre = rolNombre,
                Estado = "Activo",
                Permisos = new List<string> { "Clientes.Consultar" }
            });

            var revokedAccess = await client.GetAsync("/test-reportes");
            Assert.Equal(HttpStatusCode.Forbidden, revokedAccess.StatusCode);

            await rolService.ActualizarRol(new Rol
            {
                Id = rolId,
                Nombre = rolNombre,
                Estado = "Activo",
                Permisos = new List<string> { "Reportes.Consultar" }
            });

            var restoredAccess = await client.GetAsync("/test-reportes");
            Assert.Equal(HttpStatusCode.OK, restoredAccess.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
