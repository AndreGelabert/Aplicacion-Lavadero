using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Match = System.Text.RegularExpressions.Match;
using Firebase.Models;
using Firebase.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Firebase.Tests.Services;

public class LavadoDetailRazorEncodingTests
{
    [Fact]
    public async Task CompiledDetailKeepsHostileRecipeAndNamesInsideBothButtons()
    {
        const string id = "id'\" <img src=x onerror=alert(1)> &";
        const string recipeName = "recipe'\" </button><script>alert(1)</script> &";
        const string serviceName = "service\" onmouseover=\"alert(1) <img src=x> & '";
        const string stageName = "stage\" onmouseover=\"alert(1) <img src=x> & '";
        var recipe = new RecetaInsumo { InsumoId = id, NombreInsumo = recipeName, UnidadMedida = "ml", DosisTeorica = 2.5m };
        var model = new Lavado { Id = "wash", Estado = "EnProceso", ClienteId = "client", VehiculoId = "vehicle", Servicios = new()
        {
            new ServicioEnLavado { ServicioId = "direct", ServicioNombre = serviceName, Estado = "EnProceso", Receta = new() { recipe } },
            new ServicioEnLavado { ServicioId = "staged", ServicioNombre = serviceName, Estado = "EnProceso", Etapas = new()
            {
                new EtapaEnLavado { EtapaId = "stage", Nombre = stageName, Estado = "EnProceso", Receta = new() { recipe } }
            } }
        } };
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Firebase.csproj"))) root = root.Parent;
        Assert.NotNull(root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(AuditoriaController).Assembly.GetName().Name, EnvironmentName = "Development", ContentRootPath = root.FullName });
        builder.Services.AddControllersWithViews();
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(PermisoClaim.Tipo, "Lavados.Modificar") }, "test")) };
        var context = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var view = scope.ServiceProvider.GetRequiredService<IRazorViewEngine>().GetView(null, "/Views/Lavados/_LavadoDetail.cshtml", false);
        Assert.True(view.Success, string.Join(", ", view.SearchedLocations ?? Array.Empty<string>()));
        var data = new ViewDataDictionary<Lavado>(new EmptyModelMetadataProvider(), new ModelStateDictionary()) { Model = model };
        data["HerramientasIds"] = new HashSet<string> { id };
        using var output = new StringWriter();
        await view.View.RenderAsync(new ViewContext(context, view.View, data, new TempDataDictionary(http, Mock.Of<ITempDataProvider>()), output, new HtmlHelperOptions()));

        var html = output.ToString();
        Assert.DoesNotMatch(@"<(?:script|img)\b", html);
        var buttons = Regex.Matches(html, """<button\b(?:[^'">]|'[^']*'|"[^"]*")*>""")
            .Cast<Match>().Where(m => m.Value.Contains("data-receta=")).ToArray();
        Assert.Equal(2, buttons.Length);
        string Attribute(string tag, string name)
        {
            var match = Regex.Match(tag, $"(?:^|\\s){name}=(?:\"([^\"]*)\"|'([^']*)')");
            Assert.True(match.Success, $"Missing {name}: {tag}");
            return WebUtility.HtmlDecode(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
        }
        foreach (var button in buttons)
        {
            var tag = button.Value;
            var attributeNames = Regex.Replace(tag, "'[^']*'|\"[^\"]*\"", "''");
            Assert.DoesNotMatch(@"\s(?:onmouseover|onerror)\s*=", attributeNames);
            var stage = tag.Contains("data-etapa-id=");
            if (stage) Assert.Equal("stage", Attribute(tag, "data-etapa-id"));
            Assert.Equal(stage ? "staged" : "direct", Attribute(tag, "data-servicio-id"));
            Assert.Equal("wash", Attribute(tag, "data-lavado-id"));
            Assert.Equal(stage ? stageName : serviceName, Attribute(tag, "data-nombre"));
            using var json = JsonDocument.Parse(Attribute(tag, "data-receta"));
            var item = Assert.Single(json.RootElement.EnumerateArray());
            Assert.Equal(id, item.GetProperty("InsumoId").GetString());
            Assert.Equal(recipeName, item.GetProperty("NombreInsumo").GetString());
            Assert.Equal("ml", item.GetProperty("UnidadMedida").GetString());
            Assert.Equal(2.5m, item.GetProperty("DosisTeorica").GetDecimal());
            Assert.True(item.GetProperty("EsHerramienta").GetBoolean());
        }
        Assert.Single(buttons, b => b.Value.Contains("data-etapa-id="));
        var headings = Regex.Matches(html, @"<h5\b[^>]*>([^<]*)</h5>").Cast<Match>();
        Assert.Equal(2, headings.Count(h => WebUtility.HtmlDecode(h.Groups[1].Value) == serviceName));
        var exportPath = Environment.GetEnvironmentVariable("LAVADO_DETAIL_HTML_PATH");
        if (!string.IsNullOrEmpty(exportPath)) await File.WriteAllTextAsync(exportPath, html);
    }
}
