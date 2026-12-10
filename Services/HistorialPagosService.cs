using Firebase.Models;
using Firebase.Utils;
using Google.Cloud.Firestore;

namespace Firebase.Services;

public sealed class HistorialPagosService
{
    private static readonly Dictionary<FirestoreDb, Task<IEnumerable<Lavado>>> lecturas = new(ReferenceEqualityComparer.Instance);
    private readonly FirestoreDb db;
    private readonly Func<FirestoreDb, Task<IEnumerable<Lavado>>> leer;
    public HistorialPagosService(FirestoreDb db) : this(db, async database =>
        (await database.Collection("lavados").GetSnapshotAsync()).Documents.Select(d => d.ConvertTo<Lavado>()).ToArray()) { }
    internal HistorialPagosService(FirestoreDb db, Func<FirestoreDb, Task<IEnumerable<Lavado>>> leer) { this.db = db; this.leer = leer; }

    public async Task<HistorialPagos> Obtener(FiltrosHistorialPagos filtros)
    {
        // shortcut: los pagos anidados requieren leer lavados completos, migrar a pagos indexados cuando crezca el volumen.
        Task<IEnumerable<Lavado>> lectura;
        TaskCompletionSource<IEnumerable<Lavado>>? inicio = null;
        lock (lecturas)
        {
            if (!lecturas.TryGetValue(db, out lectura!))
            {
                inicio = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lecturas[db] = lectura = inicio.Task;
            }
        }
        if (inicio != null)
        {
            try
            {
                var resultado = await leer(db);
                lock (lecturas) { lecturas.Remove(db); inicio.SetResult(resultado); }
            }
            catch (OperationCanceledException ex)
            {
                lock (lecturas) { lecturas.Remove(db); inicio.SetCanceled(ex.CancellationToken); }
            }
            catch (Exception ex)
            {
                lock (lecturas) { lecturas.Remove(db); inicio.SetException(ex); }
            }
        }
        return Calcular(await lectura, filtros);
    }

    public static HistorialPagos Calcular(IEnumerable<Lavado> lavados, FiltrosHistorialPagos filtros)
    {
        var desde = filtros.Desde.HasValue ? TimeZoneInfo.ConvertTimeToUtc(filtros.Desde.Value.Date, TimeZoneHelper.ArgentinaZone) : (DateTime?)null;
        var hasta = filtros.Hasta.HasValue ? TimeZoneInfo.ConvertTimeToUtc(filtros.Hasta.Value.Date.AddDays(1), TimeZoneHelper.ArgentinaZone) : (DateTime?)null;
        var pagos = lavados.SelectMany(l => (l.Pago?.Pagos ?? new()).Select(p => new PagoHistorial(l.Id, l.ClienteNombre, l.VehiculoPatente, p)))
            .Where(p => (!desde.HasValue || p.Pago.Fecha >= desde) && (!hasta.HasValue || p.Pago.Fecha < hasta)
                && (string.IsNullOrWhiteSpace(filtros.MedioPago) || string.Equals(p.Pago.MedioPago, filtros.MedioPago.Trim(), StringComparison.OrdinalIgnoreCase))
                && (!filtros.MontoMinimo.HasValue || p.Pago.Monto >= filtros.MontoMinimo)
                && (!filtros.MontoMaximo.HasValue || p.Pago.Monto <= filtros.MontoMaximo));
        var ordenados = filtros.Orden switch {
            "fechaAsc" => pagos.OrderBy(p => p.Pago.Fecha),
            "montoAsc" => pagos.OrderBy(p => p.Pago.Monto),
            "montoDesc" => pagos.OrderByDescending(p => p.Pago.Monto),
            _ => pagos.OrderByDescending(p => p.Pago.Fecha)
        };
        var lista = ordenados.ThenBy(p => p.LavadoId).ThenBy(p => p.Pago.Id).ToArray();
        filtros.Pagina = Math.Clamp(filtros.Pagina, 1, Math.Max(1, (int)(((long)lista.Length + 24) / 25)));
        return new HistorialPagos { Filtros = filtros, Pagos = lista.Skip((filtros.Pagina - 1) * 25).Take(25).ToArray(), CantidadTotal = lista.Length, Total = lista.Sum(p => p.Pago.Monto) };
    }
}
