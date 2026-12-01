using Firebase.Models;
using Firebase.Services;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;

namespace Firebase.Tests.Integration;

public sealed class InformesDesviosIntegrationTests
{
    private static FirestoreDb Db() => new FirestoreDbBuilder
    {
        ProjectId = "demo-insumos-" + Guid.NewGuid().ToString("N")[..16],
        EmulatorDetection = EmulatorDetection.EmulatorOnly
    }.Build();

    [LocalFirestoreFact]
    public async Task InformeDistingueDesviosRealesIncluidoCeroYRechazoEsAtomico()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var servicios = new ServicioService(db);
        var stock = new StockService(db);
        var insumos = new InsumoService(db);
        var lavados = new LavadoService(db, servicios, new PaqueteServicioService(db, servicios, cache), new PersonalService(db), new ConfiguracionService(db, cache), stock);
        var item = new Insumo { Nombre = "Jabon", Tipo = "Quimico", UnidadMedida = "ml", StockMinimo = 1, StockMaximo = 2 };
        Assert.True((await insumos.Guardar(item, true)).EsExitoso);
        Assert.True((await stock.Ajustar(item.Id, 10, true, "Ingreso", "actor")).EsExitoso);
        foreach (var id in new[] { "cero", "mayor" })
        {
            await lavados.ActualizarLavado(new Lavado { Id = id, Estado = "EnProceso", ClienteId = "c", VehiculoId = "v", FechaCreacion = DateTime.UtcNow, Servicios = new() { new ServicioEnLavado { ServicioId = "s", Estado = "EnProceso", Etapas = new() { new EtapaEnLavado { EtapaId = "e", Estado = "EnProceso", Receta = new() { new RecetaInsumo { InsumoId = item.Id, DosisTeorica = 2 } } } } } } });
        }
        var cero = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [item.Id] = 0 });
        var mayor = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [item.Id] = 3 });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => lavados.FinalizarEtapa("cero", "s", "e", cero));
        Assert.Equal("Debe informar la justificación del desvío.", error.Message);
        Assert.Equal(10, (await insumos.Obtener(item.Id))!.StockActual);
        Assert.Single(await stock.ObtenerMovimientos(item.Id));
        Assert.False((await db.Collection("consumosEtapa").Document("cero_s_e").GetSnapshotAsync()).Exists);
        Assert.Empty((await db.Collection("desviosConsumo").GetSnapshotAsync()).Documents);
        Assert.Equal("EnProceso", (await lavados.ObtenerLavado("cero"))!.Servicios[0].Etapas[0].Estado);
        Assert.True(await lavados.FinalizarEtapa("cero", "s", "e", cero, "Sin uso"));
        var persistido = Assert.Single((await db.Collection("desviosConsumo").GetSnapshotAsync()).Documents);
        var desvio = persistido.ConvertTo<DesvioConsumo>();
        Assert.Equal("cero_s_e", desvio.ReferenciaId);
        Assert.Equal(item.Id, desvio.InsumoId);
        Assert.Equal(2, desvio.Esperado);
        Assert.Equal(0, desvio.Real);
        Assert.Equal("Sin uso", desvio.Justificacion);
        Assert.True((await db.Collection("consumosEtapa").Document("cero_s_e").GetSnapshotAsync()).Exists);
        Assert.False(await lavados.FinalizarEtapa("cero", "s", "e", cero, "Sin uso"));
        Assert.Equal(persistido.Id, Assert.Single((await db.Collection("desviosConsumo").GetSnapshotAsync()).Documents).Id);
        Assert.Equal(10, (await insumos.Obtener(item.Id))!.StockActual);
        Assert.Single(await stock.ObtenerMovimientos(item.Id));
        var informeCero = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        var reportado = Assert.Single(informeCero.Desvios);
        Assert.Equal(desvio.ReferenciaId, reportado.Referencia);
        Assert.Equal(desvio.Esperado, reportado.Esperado);
        Assert.Equal(desvio.Real, reportado.Real);
        Assert.Equal(desvio.Justificacion, reportado.Justificacion);
        Assert.Empty(informeCero.Justificaciones);
        await lavados.FinalizarEtapa("mayor", "s", "e", mayor, "Uso extra");
        await lavados.FinalizarEtapa("mayor", "s", "e", mayor, "Uso extra");
        Assert.Equal(7, (await insumos.Obtener(item.Id))!.StockActual);
        Assert.Single((await stock.ObtenerMovimientos(item.Id)).Where(m => m.Tipo == "ConsumoEtapa"));
        var informe = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(informe));
        var desvios = json.RootElement.GetProperty("Desvios");
        Assert.Equal(2, desvios.GetArrayLength());
        var justificacion = Assert.Single(informe.Justificaciones);
        Assert.Equal("mayor_s_e", justificacion.Referencia);
        Assert.Equal("Uso extra", justificacion.Justificacion);
        Assert.Contains(desvios.EnumerateArray(), x => x.GetProperty("Referencia").GetString() == "cero_s_e" && x.GetProperty("Real").GetDecimal() == 0 && x.GetProperty("Esperado").GetDecimal() == 2);
        Assert.Contains(desvios.EnumerateArray(), x => x.GetProperty("Referencia").GetString() == "mayor_s_e" && x.GetProperty("Real").GetDecimal() == 3 && x.GetProperty("Esperado").GetDecimal() == 2);
    }

    [LocalFirestoreFact]
    public async Task ConsumoParcialConservaTeoricoOmitidoSinCrearDesvio()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var servicios = new ServicioService(db);
        var stock = new StockService(db);
        var insumos = new InsumoService(db);
        var lavados = new LavadoService(db, servicios, new PaqueteServicioService(db, servicios, cache), new PersonalService(db), new ConfiguracionService(db, cache), stock);
        var primero = new Insumo { Nombre = "Jabon", Tipo = "Quimico", UnidadMedida = "ml", StockMinimo = 1, StockMaximo = 2 };
        var segundo = new Insumo { Nombre = "Cera", Tipo = "Quimico", UnidadMedida = "ml", StockMinimo = 1, StockMaximo = 2 };
        foreach (var item in new[] { primero, segundo })
        {
            Assert.True((await insumos.Guardar(item, true)).EsExitoso);
            Assert.True((await stock.Ajustar(item.Id, 20, true, "Ingreso", "actor")).EsExitoso);
        }
        foreach (var conEtapa in new[] { true, false })
        {
            var id = conEtapa ? "etapa" : "servicio";
            var receta = new List<RecetaInsumo> { new() { InsumoId = primero.Id, DosisTeorica = 2 }, new() { InsumoId = segundo.Id, DosisTeorica = 3 } };
            var servicio = new ServicioEnLavado { ServicioId = "s", Estado = "EnProceso", Receta = conEtapa ? new() : receta, Etapas = conEtapa ? new() { new EtapaEnLavado { EtapaId = "e", Estado = "EnProceso", Receta = receta } } : new() };
            await lavados.ActualizarLavado(new Lavado { Id = id, Estado = "EnProceso", ClienteId = "c", VehiculoId = "v", FechaCreacion = DateTime.UtcNow, Servicios = new() { servicio } });
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [primero.Id] = 2 });
            var validacion = conEtapa ? await lavados.ValidarFinalizacionEtapa(id, "s", "e", json) : await lavados.ValidarFinalizacionServicio(id, "s", json);
            Assert.True(validacion.EsExitoso, validacion.MensajeError);
            if (conEtapa) Assert.True(await lavados.FinalizarEtapa(id, "s", "e", json));
            else await lavados.FinalizarServicio(id, "s", json);
            var finalizado = (await lavados.ObtenerLavado(id))!.Servicios[0];
            Assert.Equal("Realizado", conEtapa ? finalizado.Etapas[0].Estado : finalizado.Estado);
        }
        Assert.Equal(16, (await insumos.Obtener(primero.Id))!.StockActual);
        Assert.Equal(14, (await insumos.Obtener(segundo.Id))!.StockActual);
        Assert.Equal(2, (await stock.ObtenerMovimientos(segundo.Id)).Count(m => m.Tipo == "ConsumoEtapa"));
        var informe = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        Assert.Empty(informe.Desvios);
    }

    [LocalFirestoreFact]
    public async Task FinalizacionesConcurrentesRegistranCadaDesvioUnaSolaVez()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var servicios = new ServicioService(db);
        var stock = new StockService(db);
        var insumos = new InsumoService(db);
        var lavados = new LavadoService(db, servicios, new PaqueteServicioService(db, servicios, cache), new PersonalService(db), new ConfiguracionService(db, cache), stock);
        var item = new Insumo { Nombre = "Jabon", Tipo = "Quimico", UnidadMedida = "ml", StockMinimo = 1, StockMaximo = 2 };
        Assert.True((await insumos.Guardar(item, true)).EsExitoso);
        Assert.True((await stock.Ajustar(item.Id, 10, true, "Ingreso", "actor")).EsExitoso);
        foreach (var (id, real) in new[] { ("cero", 0m), ("mayor", 3m) })
        {
            await lavados.ActualizarLavado(new Lavado { Id = id, Estado = "EnProceso", ClienteId = "c", VehiculoId = "v", FechaCreacion = DateTime.UtcNow, Servicios = new() { new ServicioEnLavado { ServicioId = "s", Estado = "EnProceso", Etapas = new() { new EtapaEnLavado { EtapaId = "e", Estado = "EnProceso", Receta = new() { new RecetaInsumo { InsumoId = item.Id, DosisTeorica = 2 } } } } } } });
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [item.Id] = real });
            var resultados = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => lavados.FinalizarEtapa(id, "s", "e", json, "Justificado")));
            Assert.Single(resultados, x => x);
            Assert.False(await lavados.FinalizarEtapa(id, "s", "e", json, "Justificado"));
            Assert.Equal("Realizado", (await lavados.ObtenerLavado(id))!.Servicios[0].Etapas[0].Estado);
        }
        Assert.Equal(7, (await insumos.Obtener(item.Id))!.StockActual);
        var movimientos = await stock.ObtenerMovimientos(item.Id);
        Assert.Equal(2, movimientos.Count);
        var consumo = Assert.Single(movimientos, m => m.Tipo == "ConsumoEtapa");
        Assert.Equal(-3, consumo.Cantidad); Assert.Equal("mayor_s_e", consumo.ReferenciaId);
        var informe = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        Assert.Equal(2, informe.Desvios.Length);
        Assert.Contains(informe.Desvios, d => d.Referencia == "cero_s_e" && d.Esperado == 2 && d.Real == 0 && d.Justificacion == "Justificado");
        Assert.Contains(informe.Desvios, d => d.Referencia == "mayor_s_e" && d.Esperado == 2 && d.Real == 3 && d.Justificacion == "Justificado");
    }

    [LocalFirestoreFact]
    public async Task DesviosAgrupanRecetaYConviertenUnidadesAntesDeValidar()
    {
        var db = Db();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var servicios = new ServicioService(db);
        var stock = new StockService(db);
        var insumos = new InsumoService(db);
        var lavados = new LavadoService(db, servicios, new PaqueteServicioService(db, servicios, cache), new PersonalService(db), new ConfiguracionService(db, cache), stock);
        var item = new Insumo { Nombre = "Jabon", Tipo = "Quimico", UnidadMedida = "ml", StockMinimo = 1, StockMaximo = 2 };
        Assert.True((await insumos.Guardar(item, true)).EsExitoso);
        Assert.True((await stock.Ajustar(item.Id, 10000, true, "Ingreso", "actor")).EsExitoso);
        foreach (var (id, unidades, conEtapa, real) in new[] { ("duplicado", false, true, 3m), ("convertido", true, false, 3m), ("cero", true, true, 0m) })
        {
            var receta = new List<RecetaInsumo> { new() { InsumoId = item.Id, DosisTeorica = 1, UnidadMedida = unidades ? "l" : "ml" }, new() { InsumoId = item.Id, DosisTeorica = 2, UnidadMedida = unidades ? "l" : "ml" } };
            var servicio = new ServicioEnLavado { ServicioId = "s", Estado = "EnProceso", Receta = conEtapa ? new() : receta, Etapas = conEtapa ? new() { new EtapaEnLavado { EtapaId = "e", Estado = "EnProceso", Receta = receta } } : new() };
            await lavados.ActualizarLavado(new Lavado { Id = id, Estado = "EnProceso", ClienteId = "c", VehiculoId = "v", FechaCreacion = DateTime.UtcNow, Servicios = new() { servicio } });
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [item.Id] = real });
            var validacion = conEtapa ? await lavados.ValidarFinalizacionEtapa(id, "s", "e", json, real == 0 ? "Sin uso" : null) : await lavados.ValidarFinalizacionServicio(id, "s", json);
            Assert.True(validacion.EsExitoso, validacion.MensajeError);
            if (conEtapa) { await lavados.FinalizarEtapa(id, "s", "e", json, real == 0 ? "Sin uso" : null); await lavados.FinalizarEtapa(id, "s", "e", json, real == 0 ? "Sin uso" : null); }
            else { await lavados.FinalizarServicio(id, "s", json); await lavados.FinalizarServicio(id, "s", json); }
        }
        var mezcla = new List<RecetaInsumo> { new() { InsumoId = item.Id, DosisTeorica = 1, UnidadMedida = "l" }, new() { InsumoId = item.Id, DosisTeorica = 2, UnidadMedida = "ml" } };
        await lavados.ActualizarLavado(new Lavado { Id = "mezcla", Estado = "EnProceso", ClienteId = "c", VehiculoId = "v", FechaCreacion = DateTime.UtcNow, Servicios = new() { new ServicioEnLavado { ServicioId = "s", Estado = "EnProceso", Receta = mezcla } } });
        var ambiguo = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, decimal> { [item.Id] = 0 });
        var validacionMezcla = await lavados.ValidarFinalizacionServicio("mezcla", "s", ambiguo, "Sin uso");
        Assert.False(validacionMezcla.EsExitoso);
        Assert.Equal("El consumo real requiere una única unidad de receta por producto.", validacionMezcla.MensajeError);
        var errorMezcla = await Assert.ThrowsAsync<InvalidOperationException>(() => lavados.FinalizarServicio("mezcla", "s", ambiguo, "Sin uso"));
        Assert.Equal(validacionMezcla.MensajeError, errorMezcla.Message);
        Assert.Equal("EnProceso", (await lavados.ObtenerLavado("mezcla"))!.Servicios[0].Estado);
        Assert.Equal(6997, (await insumos.Obtener(item.Id))!.StockActual);
        var informe = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        var desvio = Assert.Single(informe.Desvios);
        Assert.Equal("cero_s_e", desvio.Referencia); Assert.Equal(3000, desvio.Esperado); Assert.Equal(0, desvio.Real);
        Assert.Equal(2, (await stock.ObtenerMovimientos(item.Id)).Count(m => m.Tipo == "ConsumoEtapa"));
    }

    [LocalFirestoreFact]
    public async Task ConsumoDeRecetaConDesvioRegistraCantidadRealYJustificacion()
    {
        var db = Db();
        await db.Collection("insumos").Document("i1").SetAsync(new Insumo
        {
            Id = "i1", Nombre = "Químico", Tipo = "Quimico", UnidadMedida = "ml", StockActual = 10m
        });
        var stock = new StockService(db);
        var receta = new[] { new RecetaInsumo { InsumoId = "i1", DosisTeorica = 3m } };

        await stock.ConsumirReceta("lavado-servicio-etapa-desvio", receta,
            new Dictionary<string, decimal> { ["i1"] = 2.5m }, "Derrame parcial");

        Assert.Equal(7.5m, (await db.Collection("insumos").Document("i1").GetSnapshotAsync()).ConvertTo<Insumo>().StockActual);
        var mov = Assert.Single((await db.Collection("movimientosStock").GetSnapshotAsync()).Documents)
            .ConvertTo<MovimientoStock>();
        Assert.Equal(nameof(TipoMovimientoStock.ConsumoEtapa), mov.Tipo);
        Assert.Equal(-2.5m, mov.Cantidad);
        Assert.Equal(7.5m, mov.SaldoResultante);
        Assert.Equal("Derrame parcial", mov.Justificacion);
        var informe = await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1));
        var desvio = Assert.Single(informe.Desvios);
        Assert.Equal("lavado-servicio-etapa-desvio", desvio.Referencia);
        Assert.Equal(3m, desvio.Esperado);
        Assert.Equal(2.5m, desvio.Real);
        Assert.Equal("Derrame parcial", desvio.Justificacion);
        await stock.ConsumirReceta("lavado-servicio-etapa-desvio", receta, new Dictionary<string, decimal> { ["i1"] = 2.5m }, "Derrame parcial");
        Assert.Single((await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1))).Desvios);
        Assert.Single((await db.Collection("movimientosStock").GetSnapshotAsync()).Documents);
        Assert.Equal(7.5m, (await db.Collection("insumos").Document("i1").GetSnapshotAsync()).ConvertTo<Insumo>().StockActual);
    }

    [LocalFirestoreFact]
    public async Task ConsumoDeRecetaCeroRegistraDesvioSinMovimiento()
    {
        var db = Db();
        await db.Collection("insumos").Document("i1").SetAsync(new Insumo { Id = "i1", Nombre = "Químico", Tipo = "Quimico", UnidadMedida = "ml", StockActual = 10m });
        var stock = new StockService(db);
        var receta = new[] { new RecetaInsumo { InsumoId = "i1", DosisTeorica = 3m } };
        await stock.ConsumirReceta("cero", receta, new Dictionary<string, decimal> { ["i1"] = 0m }, "Sin uso");
        await stock.ConsumirReceta("cero", receta, new Dictionary<string, decimal> { ["i1"] = 0m }, "Sin uso");
        var desvio = Assert.Single((await new InformesService(db).Obtener("desvios", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(1))).Desvios);
        Assert.Equal("cero", desvio.Referencia);
        Assert.Equal(3m, desvio.Esperado);
        Assert.Equal(0m, desvio.Real);
        Assert.Equal("Sin uso", desvio.Justificacion);
        Assert.Empty((await db.Collection("movimientosStock").GetSnapshotAsync()).Documents);
        Assert.Equal(10m, (await db.Collection("insumos").Document("i1").GetSnapshotAsync()).ConvertTo<Insumo>().StockActual);
    }

}
