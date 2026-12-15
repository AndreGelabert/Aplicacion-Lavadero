using Firebase.Controllers;
using FirebaseLoginCustom.Controllers;
using Firebase.Models;
using Firebase.Services;
using Firebase.Utils;
using Google.Api.Gax;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Firebase.Tests.Integration;

public sealed class CursorPaginationIntegrationTests
{
    private static FirestoreDb Db() => new FirestoreDbBuilder
    {
        ProjectId = "demo-pag-" + Guid.NewGuid().ToString("N")[..16],
        EmulatorDetection = EmulatorDetection.EmulatorOnly
    }.Build();

    [LocalFirestoreFact]
    public async Task Turnos_ListarPaginado_PagesForwardAndBackwardAcrossEqualTimestamps()
    {
        var db = Db();
        var baseUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        await db.Collection("clientes").Document("c1").SetAsync(new Dictionary<string, object>
        {
            ["NombreCompleto"] = "Ana Perez",
            ["Estado"] = "Activo"
        });
        await db.Collection("vehiculos").Document("v1").SetAsync(new Dictionary<string, object>
        {
            ["Patente"] = "AA111BB",
            ["Marca"] = "Fiat",
            ["Modelo"] = "Cronos"
        });

        var docs = new[]
        {
            ("t1", baseUtc.AddHours(1), "Pendiente"),
            ("t2", baseUtc.AddHours(1), "Pendiente"), // same InicioUtc tie-breaker
            ("t3", baseUtc.AddHours(2), "Completado"),
            ("t4", baseUtc.AddHours(3), "Pendiente"),
            ("t5", baseUtc.AddHours(4), "Pendiente")
        };

        foreach (var (id, inicio, estado) in docs)
        {
            await db.Collection("turnos").Document(id).SetAsync(new Turno
            {
                Id = id,
                ClienteId = "c1",
                Estado = estado,
                InicioUtc = inicio,
                FinUtc = inicio.AddMinutes(30),
                PrecioAcordado = 1000m,
                Vehiculos = new List<VehiculoEnTurno>
                {
                    new() { VehiculoId = "v1" }
                }
            });
        }

        var service = new TurnoConsultaService(db);

        // Desc fast-path page 1 (size 2): t5, t4
        var p1 = await service.ListarPaginado(pageSize: 2, sortBy: "Fecha", sortOrder: "desc");
        Assert.Equal(new[] { "t5", "t4" }, p1.Items.Select(x => x.Id).ToArray());
        Assert.False(p1.HasPrevious);
        Assert.True(p1.HasNext);

        // Page 2: t3, t2
        Assert.True(FirestoreDateCursor.TryDecode(p1.CursorSiguiente, out var c2, out _));
        var p2 = await service.ListarPaginado(pageSize: 2, sortBy: "Fecha", sortOrder: "desc", cursor: c2);
        Assert.Equal(new[] { "t3", "t2" }, p2.Items.Select(x => x.Id).ToArray());
        Assert.True(p2.HasPrevious);
        Assert.True(p2.HasNext);

        // Page 3: t1 (tie-breaker preserved)
        Assert.True(FirestoreDateCursor.TryDecode(p2.CursorSiguiente, out var c3, out _));
        var p3 = await service.ListarPaginado(pageSize: 2, sortBy: "Fecha", sortOrder: "desc", cursor: c3);
        Assert.Equal(new[] { "t1" }, p3.Items.Select(x => x.Id).ToArray());
        Assert.True(p3.HasPrevious);
        Assert.False(p3.HasNext);

        // Back to Page 2: t3, t2
        Assert.True(FirestoreDateCursor.TryDecode(p3.CursorAnterior, out var back2, out _));
        var p2Back = await service.ListarPaginado(pageSize: 2, sortBy: "Fecha", sortOrder: "desc", cursor: back2);
        Assert.Equal(new[] { "t3", "t2" }, p2Back.Items.Select(x => x.Id).ToArray());
        Assert.True(p2Back.HasPrevious);
        Assert.True(p2Back.HasNext);

        // Filtered by Estado=Pendiente (excludes t3)
        var pend1 = await service.ListarPaginado(filtroEstado: new List<string> { "Pendiente" }, pageSize: 2, sortBy: "Fecha", sortOrder: "desc");
        Assert.Equal(new[] { "t5", "t4" }, pend1.Items.Select(x => x.Id).ToArray());
        Assert.True(pend1.HasNext);

        // Search fallback
        var search = await service.ListarPaginado(searchTerm: "Completado", pageSize: 10);
        Assert.Single(search.Items);
        Assert.Equal("t3", search.Items[0].Id);
    }

    [LocalFirestoreFact]
    public async Task TurnosController_TablePartial_InvalidCursor_ReturnsBadRequest()
    {
        var db = Db();
        var service = new TurnoConsultaService(db);
        var controller = new TurnosController(service);

        var result = await controller.TablePartial(null, null, null, null, null, null, cursor: "bad-cursor!");

        Assert.IsType<BadRequestObjectResult>(result);
    }
}
