using Firebase.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Firebase.Tests.Controllers;

public class ReportesDashboardTests
{
    [Fact]
    public async Task RechazaRangoInvertidoSinConsultarDatos()
    {
        var controller = new ReportesController(null!);
        var result = await controller.Index(new DateTime(2025, 2, 1), new DateTime(2025, 1, 1));
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("La fecha Desde no puede ser posterior a la fecha Hasta.", badRequest.Value);
    }

    [Fact]
    public void NavegacionAutenticadaIncluyeAmbasPaginasSinPermisosDeRol()
    {
        var usuario = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            Array.Empty<System.Security.Claims.Claim>(), "test"));
        var paginas = NavegacionSistema.PaginasAutenticadas(usuario);
        Assert.Contains(paginas, m => m.Controlador == "Reportes" && m.Ruta == "/Reportes");
        Assert.Contains(paginas, m => m.Controlador == "PagosReportes" && m.Ruta == "/PagosReportes");
        Assert.Equal("/Reportes", NavegacionSistema.RutaLanding(usuario));
        Assert.Empty(NavegacionSistema.PaginasAutenticadas(new System.Security.Claims.ClaimsPrincipal()));
    }

    [Fact]
    public void PanelEstaProtegidoYDisponibleDesdeLaNavegacion()
    {
        var controller = typeof(NavegacionSistema).Assembly.GetType("ReportesController");
        Assert.NotNull(controller);
        Assert.True(Attribute.IsDefined(controller, typeof(AuthorizeAttribute)));
        Assert.NotNull(controller.GetMethod("Index"));
        Assert.True(typeof(Controller).IsAssignableFrom(controller));
        Assert.Contains(NavegacionSistema.PaginasAutenticadas(new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity("test"))), m => m.Controlador == "Reportes");
    }
}
