using System.Security.Claims;
using System.Text.Json;
using Firebase.Models;
using Firebase.Security;
using FirebaseLoginCustom.Controllers;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Firebase.Tests.Controllers;

public class LavadosExcedidosTests
{
    [Fact]
    public async Task LavadosExcedidos_ReturnsEmptyWithoutLavadosModificarPermission()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set("system_configuration", new Configuracion { MargenDuracionMaximaLavadoMinutos = 90 });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-test",
            Endpoint = "localhost:8189",
            ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure
        }.Build();

        var controller = new LavadosController(
            NullLogger<LavadosController>.Instance, null!, null!, null!, null!, null!, null!, null!,
            new ConfiguracionService(db, cache), null!, null!, null!, null!);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "emp-1"),
                    new Claim(PermisoClaim.Tipo, "Lavados.Consultar")
                }, "Test"))
            }
        };

        var result = Assert.IsType<JsonResult>(await controller.LavadosExcedidos());
        var json = JsonSerializer.SerializeToElement(result.Value);
        Assert.Empty(json.GetProperty("excedidos").EnumerateArray());
        Assert.Equal(0, json.GetProperty("margenMinutos").GetInt32());
    }

    [Fact]
    public async Task ObtenerConfiguracion_IncludesMargenDuracionMaximaLavadoMinutos()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        cache.Set("system_configuration", new Configuracion { MargenDuracionMaximaLavadoMinutos = 150 });
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-test",
            Endpoint = "localhost:8189",
            ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure
        }.Build();

        var controller = new LavadosController(
            NullLogger<LavadosController>.Instance, null!, null!, null!, null!, null!, null!, null!,
            new ConfiguracionService(db, cache), null!, null!, null!, null!);

        var result = Assert.IsType<JsonResult>(await controller.ObtenerConfiguracion());
        var json = JsonSerializer.SerializeToElement(result.Value);
        Assert.Equal(150, json.GetProperty("margenDuracionMaximaLavadoMinutos").GetInt32());
    }
}
