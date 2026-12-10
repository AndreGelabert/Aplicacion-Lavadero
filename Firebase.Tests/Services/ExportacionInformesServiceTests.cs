using System.Text;
using Firebase.Models;
using Firebase.Services;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;

namespace Firebase.Tests.Services;

public class ExportacionInformesServiceTests
{
    private static string ExtraerTextoPdf(byte[] bytes)
    {
        using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.ReadOnly);
        var paginas = new List<string>(doc.PageCount);
        foreach (var page in doc.Pages)
        {
            var sb = new StringBuilder();
            var content = ContentReader.ReadContent(page);
            ExtraerDeObjeto(content, sb);
            paginas.Add(sb.ToString());
        }
        return string.Join("\f", paginas);
    }

    private static void ExtraerDeObjeto(CObject obj, StringBuilder sb)
    {
        if (obj is CSequence seq)
        {
            foreach (var item in seq) ExtraerDeObjeto(item, sb);
        }
        else if (obj is COperator op)
        {
            if (op.OpCode.Name is "Tj" or "TJ")
            {
                foreach (var operand in op.Operands) ExtraerDeObjeto(operand, sb);
            }
            else if (op.OpCode.Name is "T*" or "Td" or "TD" or "'")
            {
                if (sb.Length > 0 && sb[^1] is not (' ' or '\n' or '-'))
                    sb.Append(' ');
            }
        }
        else if (obj is CArray arr)
        {
            foreach (var item in arr) ExtraerDeObjeto(item, sb);
        }
        else if (obj is CString str)
        {
            sb.Append(str.Value);
        }
    }

    [Theory]
    [InlineData("excel")]
    [InlineData("pdf")]
    public void DemandaExportaDetallePorOrden(string formato)
    {
        var informe = new InformeVista
        {
            Tipo = "demanda",
            NombreLavadero = "Lavadero Norte",
            GeneradoPor = "Rubén Viera",
            Demanda = new DemandaPanel([], [], 0, 0, 0, 0, 0)
            {
                Detalle =
                [
                    new("orden-centinela", "Paquete", "paquete-centinela", 1, "Paquete Full", "Juan Pérez", "Renault Kwid Rojo - AD582IF"),
                    new("orden-centinela", "Servicio", "servicio-centinela", 1, "Lavado Motor", "Juan Pérez", "Renault Kwid Rojo - AD582IF")
                ]
            }
        };
        var bytes = new ExportacionInformesService().Generar(informe, formato);
        if (formato == "excel")
        {
            using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
            var hoja = libro.Worksheet(1);
            var filas = hoja.RowsUsed().Select(r => Enumerable.Range(1, 5).Select(c => r.Cell(c).GetString()).ToArray()).ToArray();
            Assert.Contains(filas, f => f.SequenceEqual(new[] { "Renault Kwid Rojo - AD582IF", "Juan Pérez", "Paquete", "Paquete Full", "1" }));
            Assert.Contains(filas, f => f.SequenceEqual(new[] { "Renault Kwid Rojo - AD582IF", "Juan Pérez", "Servicio", "Lavado Motor", "1" }));
        }
        else
        {
            var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(bytes), @"\s+", " ");
            Assert.Contains("Lavadero Norte", texto);
            Assert.Contains("Rubén Viera", texto);
            Assert.Contains("Renault Kwid Rojo", texto);
            Assert.Contains("AD582IF", texto);
            Assert.Contains("Paquete Full", texto);
            Assert.Contains("Lavado Motor", texto);
            Assert.Contains("Página 1 de 1", texto);
        }
    }

    [Fact]
    public void DemandaVaciaExportaSeccionesYAdvertencias()
    {
        var informe = new InformeVista { Tipo = "demanda" };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        var textos = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("Paquetes registrados", textos);
        Assert.Contains("Servicios realizados", textos);
        Assert.Contains("No hay datos para los filtros seleccionados.", textos);
        Assert.Contains(textos, x => x.Contains("Finalizados sin fecha UTC válida"));
    }

    [Fact]
    public void DemandaExportaRankingsProporcionYAdvertenciaEnAmbosFormatos()
    {
        var informe = new InformeVista
        {
            Tipo = "demanda",
            Demanda = new DemandaPanel([new("p-1", "Paquete A", 3)], [new("s-1", "Servicio B", 2)], 4, 5, 6, 7, 8)
            {
                Detalle = [new("orden-1", "Paquete", "otro-paquete", 1, "Otro Paquete", "Cliente", "Auto - AA111AA")]
            }
        };
        var servicio = new ExportacionInformesService();
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(servicio.Generar(informe, "excel")));
        var hoja = libro.Worksheet(1);
        var celdas = hoja.CellsUsed().Select(c => c.GetString()).ToArray();
        foreach (var valor in new[] { "Paquetes registrados", "Servicios realizados", "Paquete A", "Servicio B", "100,0%", informe.AvisoDemanda })
            Assert.Contains(valor, celdas);
        var paquete = hoja.CellsUsed().Single(c => c.GetString() == "Paquete A").Address.RowNumber;
        var servicioFila = hoja.CellsUsed().Single(c => c.GetString() == "Servicio B").Address.RowNumber;
        Assert.Equal(3, hoja.Cell(paquete, 2).GetDouble());
        Assert.Equal(2, hoja.Cell(servicioFila, 2).GetDouble());
        var tituloPaquetes = hoja.CellsUsed().Single(c => c.GetString() == "Paquetes registrados").Address.RowNumber;
        var tituloServicios = hoja.CellsUsed().Single(c => c.GetString() == "Servicios realizados").Address.RowNumber;
        Assert.True(tituloPaquetes < paquete && paquete < tituloServicios && tituloServicios < servicioFila);
        Assert.Equal(new[] { "Paquete", "Cantidad", "Proporción" }, Enumerable.Range(1, 3).Select(c => hoja.Cell(tituloPaquetes + 1, c).GetString()));
        Assert.Equal(new[] { "Servicio", "Cantidad", "Proporción" }, Enumerable.Range(1, 3).Select(c => hoja.Cell(tituloServicios + 1, c).GetString()));
        Assert.DoesNotContain("No hay datos para los filtros seleccionados.", celdas);

        var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(servicio.Generar(informe, "pdf")), @"\s+", " ");
        foreach (var valor in new[] { "Paquetes registrados", "Servicios realizados", "Paquete A", "Servicio B", "100,0%", informe.AvisoDemanda })
            Assert.Contains(valor, texto);
        Assert.DoesNotContain("No hay datos para los filtros seleccionados.", texto);
    }

    [Fact]
    public void AgendaVaciaExcelInformaFuenteYAusenciaDeDatos()
    {
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(new InformeVista { Tipo = "agenda" }, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("Inicio (ART)", celdas);
        Assert.Contains("No hay datos para los filtros seleccionados.", celdas);
        Assert.Contains(celdas, c => c.Contains("sin fecha UTC válida"));
    }

    [Theory]
    [InlineData("lavados", false)]
    [InlineData("lavados", true)]
    [InlineData("visitas", false)]
    [InlineData("visitas", true)]
    public void ExportacionesFinalizadosConservanFilasAvisoYEstadoVacio(string tipo, bool vacio)
    {
        const string aviso = "Fuente: lavados, fecha real de finalización UTC; período por días de Argentina. Incluye realizados y realizados parcialmente; excluye cancelados y no finalizados. Cobertura histórica desconocida; no se infieren visitas anteriores ni clientes perdidos. Finalizados sin fecha UTC válida (sin período identificable): 2. Finalizados del período sin cliente identificable (excluidos de visitas): 1.";
        const string sinDatos = "No hay datos para los filtros seleccionados.";
        var fecha = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var informe = new InformeVista
        {
            Tipo = tipo,
            SinFecha = 2,
            SinCliente = 1,
            Lavados = vacio ? [] : [new("orden-primera", "Realizado", "cliente-1", fecha, "Juan Pérez", "Ford Fiesta - AA111BB", 15000m), new("orden-ultima", "RealizadoParcialmente", "cliente-1", fecha.AddHours(1), "Juan Pérez", "Fiat Cronos - CC222DD", 20000m)],
            Visitas = vacio ? [] : [new("cliente-1", 2, "Juan Pérez")]
        };
        var servicio = new ExportacionInformesService();
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(servicio.Generar(informe, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains(aviso, celdas);
        Assert.Equal(vacio, celdas.Contains(sinDatos));
        Assert.Equal(!vacio, celdas.Contains("Ford Fiesta - AA111BB"));
        Assert.Equal(!vacio, celdas.Contains("Fiat Cronos - CC222DD"));
        Assert.Equal(!vacio, celdas.Contains("Realizado Parcialmente"));

        var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(servicio.Generar(informe, "pdf")), @"\s+", " ");
        Assert.Contains(aviso, texto);
        Assert.Equal(vacio, texto.Contains(sinDatos));
        Assert.Equal(!vacio, texto.Contains("Ford Fiesta") && texto.Contains("AA111BB"));
        Assert.Equal(!vacio, texto.Contains("Fiat Cronos") && texto.Contains("CC222DD"));
    }

    [Fact]
    public void VisitasExcelIncluyeDetalleDeCadaLavadoPorCliente()
    {
        var fecha = new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc);
        var informe = new InformeVista
        {
            Tipo = "visitas",
            Visitas = [new VisitaInforme("cliente-1", 2, "Juan Pérez")],
            Lavados = [new LavadoFinalizadoInforme("orden-1", "Realizado", "cliente-1", fecha, "Juan Pérez", "Auto 1 - AA111AA"), new LavadoFinalizadoInforme("orden-2", "Realizado", "cliente-1", fecha.AddHours(1), "Juan Pérez", "Auto 2 - BB222BB")]
        };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("Auto 1 - AA111AA", celdas);
        Assert.Contains("Auto 2 - BB222BB", celdas);
        Assert.Contains("Juan Pérez", celdas);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InventarioSinMovimientosInformaEnAmbosFormatosYConservaFilas(bool catalogo)
    {
        var informe = new InformeVista { Tipo = "inventario", Balances = catalogo ? [new BalanceInforme("Jabón", "ml", null, 0, 0, null)] : [] };
        var servicio = new ExportacionInformesService();
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(servicio.Generar(informe, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("No se registraron movimientos en el período.", celdas);
        Assert.Equal(catalogo, celdas.Contains("Jabón"));
        if (catalogo) Assert.Contains("Desconocido", celdas);

        var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(servicio.Generar(informe, "pdf")), @"\s+", " ");
        Assert.Contains("No se registraron movimientos en el período.", texto);
        Assert.Equal(catalogo, texto.Contains("Jabón"));
        if (catalogo) Assert.Contains("Desconocido", texto);
    }

    [Fact]
    public void PdfPaginaMuchasFilasYConservaPrimeraYUltima()
    {
        var informe = new InformeVista { Tipo = "consumo", Consumos = Enumerable.Range(1, 150).Select(i => new ConsumoInforme($"orden-{i:D3}", "Lavado", "Jabón", "ml", i)).ToArray() };
        var bytes = new ExportacionInformesService().Generar(informe, "pdf");
        using var documento = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        Assert.True(documento.PageCount > 1);

        var texto = ExtraerTextoPdf(bytes);
        var paginas = texto.Split('\f', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(documento.PageCount, paginas.Length);
        Assert.Contains("orden-001", paginas[0]);
        Assert.Contains("orden-150", paginas[^1]);
        Assert.Contains($"Página {documento.PageCount} de {documento.PageCount}", paginas[^1]);
    }

    [Fact]
    public void ExportacionNoDependeDeQuestPdfCommunity()
    {
        Assert.DoesNotContain(typeof(ExportacionInformesService).Assembly.GetReferencedAssemblies(), x => x.Name == "QuestPDF");
    }

    [Fact]
    public void PdfUtilizaFuenteIncluidaEnLaAplicacion()
    {
        Assert.Contains("Firebase.Assets.Fonts.Lato-Regular.ttf", typeof(ExportacionInformesService).Assembly.GetManifestResourceNames());
        var pdf = new ExportacionInformesService().Generar(new InformeVista(), "pdf");
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public void GeneraArchivosRealesParaAmbosFormatos()
    {
        var informe = new InformeVista { Tipo = "consumo", Desde = new DateTime(2025, 1, 1), Hasta = new DateTime(2025, 1, 2), Consumos = new[] { new ConsumoInforme("orden", "Lavado", "Jabón", "ml", 5) } };
        var tipo = typeof(InformesService).Assembly.GetType("Firebase.Services.ExportacionInformesService");
        Assert.NotNull(tipo);
        var servicio = Activator.CreateInstance(tipo);
        var generar = tipo.GetMethod("Generar")!;
        var pdf = (byte[])generar.Invoke(servicio, new object[] { informe, "pdf" })!;
        var excel = (byte[])generar.Invoke(servicio, new object[] { informe, "excel" })!;
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(new byte[] { 0x50, 0x4b }, excel.Take(2));
    }

    [Fact]
    public void ExcelIncluyeAdvertenciaSobreLimitacionesHistoricas()
    {
        var informe = new InformeVista { Tipo = "inventario", Balances = new[] { new BalanceInforme("Jabón", "ml", null, 0, 0, null) } };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        Assert.Contains(libro.Worksheet(1).CellsUsed(), c => c.GetString().Contains("historia", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExcelMuestraSaldosDesconocidosSinConvertirlosEnCero()
    {
        var informe = new InformeVista { Tipo = "inventario", Balances = new[] { new BalanceInforme("Jabón", "ml", null, 0, 0, null) } };
        var bytes = new ExportacionInformesService().Generar(informe, "excel");
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
        var hoja = libro.Worksheet(1);
        Assert.Equal("Desconocido", hoja.Cell(6, 3).GetString());
        Assert.Equal("Desconocido", hoja.Cell(6, 6).GetString());
        Assert.Equal(0, hoja.Cell(6, 4).GetDouble());
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(new ExportacionInformesService().Generar(informe, "pdf"), 0, 4));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PdfReflejaDatosYAdvertenciaDeJustificaciones(bool tieneDesvio, bool tieneJustificacion)
    {
        var informe = new InformeVista
        {
            Tipo = "desvios",
            Desde = new DateTime(2025, 1, 1),
            Hasta = new DateTime(2025, 1, 2),
            Justificaciones = tieneJustificacion ? [new(new DateTime(2025, 1, 2, 13, 14, 15, DateTimeKind.Utc), "orden-42", "Jabón", "ml", 2.5m, "Derrame")] : [],
            Desvios = tieneDesvio ? [new(new DateTime(2025, 1, 2, 13, 14, 15, DateTimeKind.Utc), "orden-cero", "Champú", "ml", 7.25m, 0, "Sin uso"), new(new DateTime(2025, 1, 2, 13, 14, 15, DateTimeKind.Utc), "orden-extra", "Cera", "ml", 4, 9.5m, "Uso extra")] : []
        };
        var bytes = new ExportacionInformesService().Generar(informe, "pdf");
        var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(bytes), @"\s+", " ");
        foreach (var valor in new[] { "Desvíos confirmados y justificaciones de consumo", "01/01/2025", "02/01/2025", "no identifican necesariamente desvíos", "Desvíos de consumo registrados", "Justificaciones de consumo registradas (desvío no inferido)" })
            Assert.Contains(valor, texto);
        var inicioDesvios = texto.IndexOf("Desvíos de consumo registrados", StringComparison.Ordinal);
        var inicioJustificaciones = texto.IndexOf("Justificaciones de consumo registradas (desvío no inferido)", StringComparison.Ordinal);
        Assert.True(inicioDesvios >= 0 && inicioDesvios < inicioJustificaciones);
        var seccionDesvios = texto[inicioDesvios..inicioJustificaciones];
        var seccionJustificaciones = texto[inicioJustificaciones..];
        Assert.Equal(!tieneDesvio, seccionDesvios.Contains("No hay desvíos registrados para los filtros seleccionados."));
        Assert.Equal(!tieneJustificacion, seccionJustificaciones.Contains("No hay datos para los filtros seleccionados."));
        if (tieneJustificacion)
            foreach (var valor in new[] { "02/01/2025 10:14", "orden-42", "Jabón", "2.5", "ml", "Derrame" }) Assert.Contains(valor, texto);
        else Assert.DoesNotContain("orden-42", texto);
        if (tieneDesvio)
        {
            Assert.Contains("02/01/2025 10:14", texto);
            Assert.Contains("orden-cero", texto);
            Assert.Contains("Sin uso", texto);
            Assert.Contains("orden-extra", texto);
            Assert.Contains("Uso extra", texto);
        }
        else Assert.DoesNotContain("orden-cero", texto);
    }

    [Fact]
    public void ExcelExportaJustificacionesDeLaVistaPrevia()
    {
        var informe = new InformeVista
        {
            Tipo = "desvios",
            NombreLavadero = "Lavadero Central",
            GeneradoPor = "María Gómez",
            Justificaciones = [new(new DateTime(2025, 1, 2, 13, 14, 15, DateTimeKind.Utc), "orden-42", "Jabón", "ml", 2.5m, "Derrame")]
        };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        var hoja = libro.Worksheet(1);
        Assert.Equal("Lavadero Central", hoja.Cell(1, 1).GetString());
        Assert.Contains("Desvíos confirmados y justificaciones de consumo", hoja.Cell(2, 1).GetString());
        Assert.Contains("María Gómez", hoja.Cell(3, 1).GetString());
        var fila = hoja.CellsUsed().Single(c => c.GetString() == "orden-42").Address.RowNumber;
        Assert.Equal("02/01/2025 10:14", hoja.Cell(fila, 1).GetString());
        Assert.Equal("orden-42", hoja.Cell(fila, 2).GetString());
        Assert.Equal("Jabón", hoja.Cell(fila, 3).GetString());
        Assert.Equal(2.5, hoja.Cell(fila, 4).GetDouble());
        Assert.Equal("ml", hoja.Cell(fila, 5).GetString());
        Assert.Equal("Derrame", hoja.Cell(fila, 6).GetString());
        Assert.Contains(hoja.CellsUsed(), c => c.GetString().Contains("no identifican necesariamente desvíos"));
    }

    [Fact]
    public void ExcelExportaDesvioCeroYJustificacionHistoricaPorSeparado()
    {
        var informe = new InformeVista
        {
            Tipo = "desvios",
            Desvios = [new(new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc), "orden", "Jabón", "ml", 2, 0, "No usado")],
            Justificaciones = [new(new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc), "histórico", "Jabón", "ml", 1, "Texto")]
        };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        var hoja = libro.Worksheet(1);
        var historico = hoja.CellsUsed().Single(c => c.GetString() == "histórico").Address.RowNumber;
        var desvio = hoja.CellsUsed().Single(c => c.GetString() == "orden").Address.RowNumber;
        Assert.True(desvio < historico);
        Assert.Equal(2, hoja.Cell(desvio, 4).GetDouble());
        Assert.Equal(0, hoja.Cell(desvio, 5).GetDouble());
        Assert.Equal("No usado", hoja.Cell(desvio, 7).GetString());
        Assert.Contains(hoja.CellsUsed(), c => c.GetString().Contains("desvío desconocido"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExcelDistingueSeccionesYEstadosVacios(bool tieneDesvio, bool tieneJustificacion)
    {
        var informe = new InformeVista
        {
            Tipo = "desvios",
            Desvios = tieneDesvio ? [new(new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc), "orden", "Jabón", "ml", 2, 0, "No usado")] : [],
            Justificaciones = tieneJustificacion ? [new(new DateTime(2025, 1, 1, 3, 0, 0, DateTimeKind.Utc), "histórico", "Cera", "kg", 1.5m, "Texto")] : []
        };
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(informe, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("Desvíos de consumo registrados", celdas);
        Assert.Contains("Justificaciones de consumo registradas (desvío no inferido)", celdas);
        Assert.Contains(InformeVista.LimitacionDesvios, celdas);
        var hoja = libro.Worksheet(1);
        var filaLimitacion = hoja.CellsUsed().Single(c => c.GetString() == InformeVista.LimitacionDesvios).Address.RowNumber;
        var filaDesvios = hoja.CellsUsed().Single(c => c.GetString() == "Desvíos de consumo registrados").Address.RowNumber;
        Assert.True(filaLimitacion < filaDesvios);
        var filaJustificaciones = hoja.CellsUsed().Single(c => c.GetString() == "Justificaciones de consumo registradas (desvío no inferido)").Address.RowNumber;
        Assert.True(filaDesvios < filaJustificaciones);
        var seccionDesvios = hoja.CellsUsed().Where(c => c.Address.RowNumber > filaDesvios && c.Address.RowNumber < filaJustificaciones).Select(c => c.GetString()).ToArray();
        var seccionJustificaciones = hoja.CellsUsed().Where(c => c.Address.RowNumber > filaJustificaciones).Select(c => c.GetString()).ToArray();
        Assert.Equal(!tieneDesvio, seccionDesvios.Contains("No hay desvíos registrados para los filtros seleccionados."));
        Assert.Equal(!tieneJustificacion, seccionJustificaciones.Contains("No hay datos para los filtros seleccionados."));
        if (tieneDesvio) foreach (var valor in new[] { "02/01/2025 00:00", "orden", "Jabón", "2", "0", "ml", "No usado" }) Assert.Contains(valor, celdas);
        if (tieneJustificacion)
        {
            foreach (var valor in new[] { "01/01/2025 00:00", "histórico", "Cera", "kg", "Texto" }) Assert.Contains(valor, celdas);
            var fila = hoja.CellsUsed().Single(c => c.GetString() == "histórico").Address.RowNumber;
            Assert.Equal(1.5, hoja.Cell(fila, 4).GetDouble());
        }
    }

    [Fact]
    public void ExcelPagosVacioExplicaFuenteYNoEsRentabilidad()
    {
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(new InformeVista { Tipo = "pagos" }, "excel")));
        var celdas = libro.Worksheet(1).CellsUsed().Select(c => c.GetString()).ToArray();
        Assert.Contains("Medio de pago", celdas);
        Assert.Contains("No hay datos para los filtros seleccionados.", celdas);
        Assert.Contains(celdas, c => c.Contains("no son rentabilidad"));
    }

    [Fact]
    public void ExcelVacioInformaAusenciaDeDatos()
    {
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(new ExportacionInformesService().Generar(new InformeVista(), "excel")));
        Assert.Contains(libro.Worksheet(1).CellsUsed(), c => c.GetString() == "No hay datos para los filtros seleccionados.");
    }

    [Fact]
    public void ExcelConservaDatosYValoresNumericos()
    {
        var informe = new InformeVista { Tipo = "inventario", Desde = new DateTime(2025, 1, 1), Hasta = new DateTime(2025, 1, 2), Balances = new[] { new BalanceInforme("Jabón", "ml", 10, 5, 3, 12) } };
        var bytes = new ExportacionInformesService().Generar(informe, "excel");
        using var libro = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
        var hoja = libro.Worksheet(1);
        Assert.Contains("01/01/2025", hoja.Cell(2, 1).GetString());
        Assert.Equal("Jabón", hoja.Cell(6, 1).GetString());
        Assert.Equal("ml", hoja.Cell(6, 2).GetString());
        Assert.Equal(ClosedXML.Excel.XLDataType.Number, hoja.Cell(6, 3).DataType);
        Assert.Equal(10, hoja.Cell(6, 3).GetDouble());
        Assert.Equal(5, hoja.Cell(6, 4).GetDouble());
        Assert.Equal(3, hoja.Cell(6, 5).GetDouble());
        Assert.Equal(12, hoja.Cell(6, 6).GetDouble());
    }

    [Fact]
    public void PdfUsaPaisajeA4PieDePaginaYEnvuelveReferenciasLargas()
    {
        var referenciaLarga = "lavado_abc1234567890_servicio_xyz9876543210_etapa_1";
        var informe = new InformeVista
        {
            Tipo = "desvios",
            NombreLavadero = "Lavadero Premium",
            GeneradoPor = "Carlos Ruiz",
            Desde = new DateTime(2025, 1, 1),
            Hasta = new DateTime(2025, 1, 2),
            Desvios = [new(new DateTime(2025, 1, 2, 10, 0, 0, DateTimeKind.Utc), referenciaLarga, "Jabón", "ml", 10, 12, "Ajuste")],
            Justificaciones = []
        };
        var bytes = new ExportacionInformesService().Generar(informe, "pdf");
        using var documento = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        Assert.True(documento.Pages[0].Width.Point > documento.Pages[0].Height.Point);

        var texto = System.Text.RegularExpressions.Regex.Replace(ExtraerTextoPdf(bytes), @"\s+", " ");
        Assert.Contains("Página 1 de 1", texto);
        Assert.Contains("Lavadero Premium", texto);
        Assert.Contains("Carlos Ruiz", texto);
        Assert.Contains("Ajuste", texto);
    }
}
