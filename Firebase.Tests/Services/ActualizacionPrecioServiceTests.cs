using Firebase.Models;
using Firebase.Services;
using Xunit;

namespace Firebase.Tests.Services;

public class ActualizacionPrecioServiceTests
{
    private static List<Servicio> CatalogoBase() =>
    [
        new Servicio { Id = "s1", Nombre = "Lavado Simple", Precio = 1000m, Tipo = "Lavado", TipoVehiculo = "Auto", TiempoEstimado = 30, Descripcion = "Base", Estado = "Activo" },
        new Servicio { Id = "s2", Nombre = "Lavado Premium", Precio = 2000m, Tipo = "Lavado", TipoVehiculo = "SUV", TiempoEstimado = 45, Descripcion = "Full", Estado = "Activo" },
        new Servicio { Id = "s3", Nombre = "Encerado", Precio = 1500m, Tipo = "Estetica", TipoVehiculo = "Auto", TiempoEstimado = 40, Descripcion = "Cera", Estado = "Activo" },
        new Servicio { Id = "s4", Nombre = "Inactivo", Precio = 500m, Tipo = "Lavado", TipoVehiculo = "Auto", TiempoEstimado = 15, Descripcion = "Baja", Estado = "Inactivo" }
    ];

    [Fact]
    public void TryConvertirFechaHoraArgentinaAUtc_ConvierteConHoraPorDefectoYExplicita()
    {
        var okDefault = ActualizacionPrecioService.TryConvertirFechaHoraArgentinaAUtc("2026-12-20", null, out var utcDefault, out var errDefault);
        Assert.True(okDefault, errDefault);
        Assert.Equal(DateTimeKind.Utc, utcDefault.Kind);
        Assert.Equal(new DateTime(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc), utcDefault);

        var okHora = ActualizacionPrecioService.TryConvertirFechaHoraArgentinaAUtc("2026-12-20", "14:30", out var utcHora, out var errHora);
        Assert.True(okHora, errHora);
        Assert.Equal(new DateTime(2026, 12, 20, 17, 30, 0, DateTimeKind.Utc), utcHora);
    }

    [Theory]
    [InlineData(null, "10:00")]
    [InlineData("20/12/2026", "10:00")]
    [InlineData("2026-12-20", "25:00")]
    public void TryConvertirFechaHoraArgentinaAUtc_RechazaEntradasInvalidas(string? fecha, string? hora)
    {
        var ok = ActualizacionPrecioService.TryConvertirFechaHoraArgentinaAUtc(fecha, hora, out _, out var error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void CalcularProyeccionMasiva_FiltraPorCriterioYOmiteInactivos()
    {
        var todos = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "Todos",
            TipoValor = "Porcentaje",
            FactorAjuste = 10m
        });
        Assert.True(todos.EsExitoso);
        Assert.Equal(3, todos.Detalles.Count);
        Assert.DoesNotContain(todos.Detalles, d => d.ServicioId == "s4");
        Assert.Equal(1100m, todos.Detalles.Single(d => d.ServicioId == "s1").PrecioNuevo);

        var porVehiculo = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "TipoVehiculo",
            ValorCriterio = "Auto",
            TipoValor = "MontoFijo",
            FactorAjuste = 250m
        });
        Assert.True(porVehiculo.EsExitoso);
        Assert.Equal(new[] { "s3", "s1" }, porVehiculo.Detalles.Select(d => d.ServicioId).ToArray());
        Assert.Equal(1250m, porVehiculo.Detalles.Single(d => d.ServicioId == "s1").PrecioNuevo);

        var porTipo = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "TipoServicio",
            ValorCriterio = "Estetica",
            TipoValor = "Porcentaje",
            FactorAjuste = -20m
        });
        Assert.True(porTipo.EsExitoso);
        var encerado = Assert.Single(porTipo.Detalles);
        Assert.Equal(1200m, encerado.PrecioNuevo);
    }

    [Fact]
    public void CalcularProyeccionMasiva_RechazaFactorCeroListaVaciaYPreciosNegativos()
    {
        var cero = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "Todos",
            TipoValor = "Porcentaje",
            FactorAjuste = 0m
        });
        Assert.False(cero.EsExitoso);

        var vacio = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "TipoVehiculo",
            ValorCriterio = "Camion",
            TipoValor = "Porcentaje",
            FactorAjuste = 15m
        });
        Assert.False(vacio.EsExitoso);

        var negativo = ActualizacionPrecioService.CalcularProyeccionMasiva(CatalogoBase(), new ActualizacionMasivaRequest
        {
            CriterioAlcance = "Todos",
            TipoValor = "MontoFijo",
            FactorAjuste = -1200m
        });
        Assert.False(negativo.EsExitoso);
        Assert.Contains("Lavado Simple", negativo.Error);
    }

    [Fact]
    public void AuditCampos_CapturarActualizacionPrecio_IncluyeCamposEsperados()
    {
        var act = new ActualizacionPrecio
        {
            Id = "a1",
            TipoAjuste = "Individual",
            CriterioAlcance = "Individual",
            ValorCriterio = "s1",
            TipoValor = "Fijo",
            FactorAjuste = 1500m,
            FechaVigencia = new DateTime(2026, 12, 20, 3, 0, 0, DateTimeKind.Utc),
            Estado = "Pendiente",
            ServiciosAfectadosIds = ["s1"],
            ServiciosDetalle = [new DetallePrecioServicio { ServicioId = "s1", ServicioNombre = "Lavado Simple", PrecioAnterior = 1000m, PrecioNuevo = 1500m }]
        };

        var captura = AuditCampos.CapturarActualizacionPrecio(act);
        Assert.Equal("Individual", captura["TipoAjuste"]);
        Assert.Equal("Pendiente", captura["Estado"]);
        Assert.Equal("1500", captura["FactorAjuste"]);
        Assert.Contains("Lavado Simple", captura["ServiciosDetalle"]);
    }
}
