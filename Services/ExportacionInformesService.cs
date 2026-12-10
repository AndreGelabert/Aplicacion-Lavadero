using ClosedXML.Excel;
using Firebase.Models;
using Firebase.Utils;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using System.Globalization;

namespace Firebase.Services;

public sealed class ExportacionInformesService
{
    private static readonly Color AzulOperativo = Color.FromRgb(26, 86, 219);
    private static readonly Color AzulClaro = Color.FromRgb(239, 246, 255);
    private static readonly Color TextoOscuro = Color.FromRgb(17, 24, 39);
    private static readonly Color TextoSecundario = Color.FromRgb(107, 114, 128);
    private static readonly Color BordeGris = Color.FromRgb(209, 213, 219);
    private static readonly Color FondoZebra = Color.FromRgb(249, 250, 251);

    static ExportacionInformesService()
    {
        GlobalFontSettings.FontResolver ??= new LatoFontResolver();
    }

    private sealed class LatoFontResolver : IFontResolver
    {
        public byte[] GetFont(string faceName)
        {
            using var fuente = typeof(ExportacionInformesService).Assembly.GetManifestResourceStream("Firebase.Assets.Fonts.Lato-Regular.ttf")!;
            using var datos = new MemoryStream();
            fuente.CopyTo(datos);
            return datos.ToArray();
        }

        public FontResolverInfo ResolveTypeface(string familyName, bool isBold, bool isItalic) => new("Lato", isBold, isItalic);
    }

    private static string EtiquetaCliente(string? nombre, string? idFallback = null)
    {
        if (!string.IsNullOrWhiteSpace(nombre)) return nombre;
        if (!string.IsNullOrWhiteSpace(idFallback)) return idFallback;
        return "Desconocido";
    }

    private static string EtiquetaVehiculo(string? vehiculoDesc, string? ordenFallback)
        => !string.IsNullOrWhiteSpace(vehiculoDesc) ? vehiculoDesc : (string.IsNullOrWhiteSpace(ordenFallback) ? "Vehículo sin identificar" : ordenFallback);

    public byte[] Generar(InformeVista informe, string formato)
    {
        var lavadero = string.IsNullOrWhiteSpace(informe.NombreLavadero) ? "LavaFácil" : informe.NombreLavadero;
        var generadoPor = string.IsNullOrWhiteSpace(informe.GeneradoPor) ? "Administrador" : informe.GeneradoPor;
        var generadoArt = ReporteFormatoHelper.FormatearFechaHoraArgentina(informe.GeneradoEnUtc == default ? DateTime.UtcNow : informe.GeneradoEnUtc);
        var periodoTexto = informe.Desde == default && informe.Hasta == default
            ? "Período no especificado"
            : $"{informe.Desde:dd/MM/yyyy} al {informe.Hasta:dd/MM/yyyy}";
        var tituloLegible = ReporteFormatoHelper.TituloInforme(informe.Tipo);

        string[] encabezados = informe.Tipo switch
        {
            "demanda" => ["Servicio", "Cantidad", "Proporción"],
            "agenda" => ["Inicio (ART)", "Cliente", "Vehículo", "Estado"],
            "pagos" => ["Fecha (ART)", "Cliente", "Vehículo", "Medio de pago", "Monto"],
            "lavados" => ["Vehículo", "Cliente", "Estado", "Finalización (ART)", "Importe"],
            "visitas" => ["Cliente", "Visitas", "Vehículo", "Estado", "Finalización (ART)"],
            "consumo" => ["Vehículo / Orden", "Servicio", "Insumo", "Cantidad", "Unidad"],
            "desvios" => ["Fecha (ART)", "Referencia", "Insumo", "Cantidad", "Unidad", "Justificación"],
            _ => ["Insumo", "Unidad", "Saldo inicial", "Entradas", "Salidas", "Saldo final"]
        };

        var totalServiciosDemanda = informe.Demanda.Servicios.Sum(x => x.Cantidad);
        var totalPaquetesDemanda = informe.Demanda.Paquetes.Sum(x => x.Cantidad);

        var filas = informe.Tipo switch
        {
            "demanda" => informe.Demanda.Servicios.Select(x => new[]
            {
                x.Nombre,
                x.Cantidad.ToString(CultureInfo.InvariantCulture),
                ReporteFormatoHelper.FormatearPorcentaje(x.Cantidad, totalServiciosDemanda)
            }).ToArray(),
            "agenda" => informe.Turnos.Select(x => new[]
            {
                ReporteFormatoHelper.FormatearFechaHoraArgentina(x.Inicio),
                EtiquetaCliente(x.ClienteNombre),
                EtiquetaVehiculo(x.VehiculoDescripcion, x.Id),
                ReporteFormatoHelper.FormatearEstadoTurno(x.Estado)
            }).ToArray(),
            "pagos" => informe.Pagos.Select(x => new[]
            {
                ReporteFormatoHelper.FormatearFechaHoraArgentina(x.Fecha),
                EtiquetaCliente(x.ClienteNombre),
                EtiquetaVehiculo(x.VehiculoDescripcion, x.Orden),
                x.Medio,
                x.Monto.ToString(CultureInfo.InvariantCulture)
            }).ToArray(),
            "lavados" => informe.Lavados.Select(x => new[]
            {
                EtiquetaVehiculo(x.VehiculoDescripcion, x.Orden),
                EtiquetaCliente(x.ClienteNombre, x.ClienteId),
                ReporteFormatoHelper.FormatearEstadoLavado(x.Estado),
                ReporteFormatoHelper.FormatearFechaHoraArgentina(x.Fecha),
                x.Precio.HasValue ? ReporteFormatoHelper.FormatearMoneda(x.Precio.Value) : "—"
            }).ToArray(),
            "visitas" => informe.Visitas.SelectMany(x => informe.Lavados.Where(l => l.ClienteId == x.ClienteId).Select(l => new[]
            {
                EtiquetaCliente(x.ClienteNombre ?? l.ClienteNombre, x.ClienteId),
                x.Cantidad.ToString(CultureInfo.InvariantCulture),
                EtiquetaVehiculo(l.VehiculoDescripcion, l.Orden),
                ReporteFormatoHelper.FormatearEstadoLavado(l.Estado),
                ReporteFormatoHelper.FormatearFechaHoraArgentina(l.Fecha)
            })).ToArray(),
            "consumo" => informe.Consumos.Select(x => new[]
            {
                !string.IsNullOrWhiteSpace(x.VehiculoDescripcion) ? x.VehiculoDescripcion : x.Orden,
                x.Servicio,
                x.Insumo,
                x.Cantidad.ToString(CultureInfo.InvariantCulture),
                x.Unidad
            }).ToArray(),
            "desvios" => informe.Justificaciones.Select(x => new[]
            {
                ReporteFormatoHelper.FormatearFechaHoraArgentina(x.Fecha),
                !string.IsNullOrWhiteSpace(x.OrdenDescripcion) ? x.OrdenDescripcion : x.Referencia,
                x.Insumo,
                x.Cantidad.ToString(CultureInfo.InvariantCulture),
                x.Unidad,
                x.Justificacion
            }).ToArray(),
            _ => informe.Balances.Select(x => new[]
            {
                x.Insumo,
                x.Unidad,
                x.Inicial?.ToString(CultureInfo.InvariantCulture) ?? "Desconocido",
                x.Entradas.ToString(CultureInfo.InvariantCulture),
                x.Salidas.ToString(CultureInfo.InvariantCulture),
                x.Final?.ToString(CultureInfo.InvariantCulture) ?? "Desconocido"
            }).ToArray()
        };

        if (formato == "excel")
            return GenerarExcel(informe, lavadero, tituloLegible, periodoTexto, generadoPor, generadoArt, encabezados, filas, totalPaquetesDemanda);
        if (formato == "pdf")
            return GenerarPdf(informe, lavadero, tituloLegible, periodoTexto, generadoPor, generadoArt, encabezados, filas, totalPaquetesDemanda);

        throw new ArgumentException("Formato no válido.", nameof(formato));
    }

    private static byte[] GenerarExcel(
        InformeVista informe,
        string lavadero,
        string tituloLegible,
        string periodoTexto,
        string generadoPor,
        string generadoArt,
        string[] encabezados,
        string[][] filas,
        int totalPaquetesDemanda)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add("Informe");
        hoja.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        hoja.PageSetup.PaperSize = XLPaperSize.A4Paper;
        hoja.PageSetup.Footer.Left.AddText($"{lavadero} · {tituloLegible}");
        hoja.PageSetup.Footer.Right.AddText("Página &P de &N");

        hoja.Cell(1, 1).Value = lavadero;
        hoja.Cell(1, 1).Style.Font.Bold = true;
        hoja.Cell(1, 1).Style.Font.FontSize = 14;
        hoja.Cell(1, 1).Style.Font.FontColor = XLColor.FromHtml("#1a56db");

        hoja.Cell(2, 1).Value = $"{tituloLegible} — Período: {periodoTexto}";
        hoja.Cell(2, 1).Style.Font.Bold = true;
        hoja.Cell(2, 1).Style.Font.FontSize = 11;

        hoja.Cell(3, 1).Value = $"Generado por: {generadoPor} · Emitido: {generadoArt} (ART)";
        hoja.Cell(3, 1).Style.Font.FontSize = 9;
        hoja.Cell(3, 1).Style.Font.FontColor = XLColor.FromHtml("#4b5563");

        var filaActual = 5;

        void EscribirCabeceraTabla(int f, string[] cols)
        {
            for (var i = 0; i < cols.Length; i++)
            {
                var celda = hoja.Cell(f, i + 1);
                celda.Value = cols[i];
                celda.Style.Font.Bold = true;
                celda.Style.Font.FontColor = XLColor.White;
                celda.Style.Fill.BackgroundColor = XLColor.FromHtml("#1a56db");
                celda.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
        }

        if (informe.Tipo == "desvios")
        {
            hoja.Cell(filaActual++, 1).Value = InformeVista.LimitacionDesvios;
            hoja.Cell(filaActual, 1).Value = "Desvíos de consumo registrados";
            hoja.Cell(filaActual, 1).Style.Font.Bold = true;
            filaActual++;
            var cabecerasDesvios = new[] { "Fecha (ART)", "Referencia", "Insumo", "Esperado", "Real", "Unidad", "Justificación" };
            EscribirCabeceraTabla(filaActual, cabecerasDesvios);
            filaActual++;
            if (informe.Desvios.Length == 0)
            {
                hoja.Cell(filaActual++, 1).Value = "No hay desvíos registrados para los filtros seleccionados.";
            }
            else
            {
                foreach (var d in informe.Desvios)
                {
                    hoja.Cell(filaActual, 1).Value = ReporteFormatoHelper.FormatearFechaHoraArgentina(d.Fecha);
                    hoja.Cell(filaActual, 2).Value = !string.IsNullOrWhiteSpace(d.OrdenDescripcion) ? d.OrdenDescripcion : d.Referencia;
                    hoja.Cell(filaActual, 3).Value = d.Insumo;
                    hoja.Cell(filaActual, 4).Value = (double)d.Esperado;
                    hoja.Cell(filaActual, 5).Value = (double)d.Real;
                    hoja.Cell(filaActual, 6).Value = d.Unidad;
                    hoja.Cell(filaActual, 7).Value = d.Justificacion;
                    filaActual++;
                }
            }
            filaActual++;
            hoja.Cell(filaActual, 1).Value = "Justificaciones de consumo registradas (desvío no inferido)";
            hoja.Cell(filaActual, 1).Style.Font.Bold = true;
            filaActual++;
        }
        else if (informe.Tipo == "demanda")
        {
            hoja.Cell(filaActual++, 1).Value = informe.AvisoDemanda;
            hoja.Cell(filaActual, 1).Value = "Paquetes registrados";
            hoja.Cell(filaActual, 1).Style.Font.Bold = true;
            filaActual++;
            EscribirCabeceraTabla(filaActual, ["Paquete", "Cantidad", "Proporción"]);
            filaActual++;
            if (informe.Demanda.Paquetes.Length == 0)
            {
                hoja.Cell(filaActual++, 1).Value = "No hay datos para los filtros seleccionados.";
            }
            else
            {
                foreach (var item in informe.Demanda.Paquetes)
                {
                    hoja.Cell(filaActual, 1).Value = item.Nombre;
                    hoja.Cell(filaActual, 2).Value = item.Cantidad;
                    hoja.Cell(filaActual, 3).Value = ReporteFormatoHelper.FormatearPorcentaje(item.Cantidad, totalPaquetesDemanda);
                    filaActual++;
                }
            }
            filaActual++;
            hoja.Cell(filaActual, 1).Value = "Servicios realizados";
            hoja.Cell(filaActual, 1).Style.Font.Bold = true;
            filaActual++;
        }

        EscribirCabeceraTabla(filaActual, encabezados);
        filaActual++;
        if (filas.Length == 0)
        {
            hoja.Cell(filaActual++, 1).Value = "No hay datos para los filtros seleccionados.";
        }
        else
        {
            for (var f = 0; f < filas.Length; f++)
            {
                for (var c = 0; c < encabezados.Length; c++)
                {
                    var celda = hoja.Cell(filaActual, c + 1);
                    var esNumero = informe.Tipo == "demanda" ? c == 1
                        : informe.Tipo == "inventario" ? c >= 2
                        : informe.Tipo == "visitas" ? c == 1
                        : informe.Tipo == "pagos" ? c == 4
                        : informe.Tipo is "consumo" or "desvios" && c == 3;
                    if (esNumero && double.TryParse(filas[f][c], NumberStyles.Number, CultureInfo.InvariantCulture, out var numero))
                    {
                        celda.Value = numero;
                        if (informe.Tipo == "pagos" && c == 4)
                            celda.Style.NumberFormat.Format = "$ #,##0.00";
                    }
                    else
                    {
                        celda.Value = filas[f][c];
                    }
                }
                filaActual++;
            }
        }

        if (informe.Tipo == "pagos" && informe.Pagos.Length > 0)
        {
            hoja.Cell(filaActual, 4).Value = "Total cobrado";
            hoja.Cell(filaActual, 4).Style.Font.Bold = true;
            hoja.Cell(filaActual, 5).Value = (double)informe.Pagos.Sum(p => p.Monto);
            hoja.Cell(filaActual, 5).Style.Font.Bold = true;
            hoja.Cell(filaActual, 5).Style.NumberFormat.Format = "$ #,##0.00";
            filaActual++;
        }

        if (informe.Tipo == "demanda")
        {
            filaActual++;
            hoja.Cell(filaActual, 1).Value = "Detalle por orden";
            hoja.Cell(filaActual, 1).Style.Font.Bold = true;
            filaActual++;
            EscribirCabeceraTabla(filaActual, ["Vehículo / Orden", "Cliente", "Categoría", "Ítem", "Cantidad"]);
            filaActual++;
            if (informe.Demanda.Detalle.Length == 0)
            {
                hoja.Cell(filaActual++, 1).Value = "No hay datos para los filtros seleccionados.";
            }
            else
            {
                foreach (var d in informe.Demanda.Detalle)
                {
                    hoja.Cell(filaActual, 1).Value = EtiquetaVehiculo(d.VehiculoDescripcion, d.LavadoId);
                    hoja.Cell(filaActual, 2).Value = EtiquetaCliente(d.ClienteNombre);
                    hoja.Cell(filaActual, 3).Value = d.Categoria;
                    hoja.Cell(filaActual, 4).Value = !string.IsNullOrWhiteSpace(d.ItemNombre) ? d.ItemNombre : d.ItemId;
                    hoja.Cell(filaActual, 5).Value = d.Cantidad;
                    filaActual++;
                }
            }
        }

        filaActual++;
        if (informe.Tipo == "inventario")
        {
            hoja.Cell(filaActual++, 1).Value = InformeVista.LimitacionInventario;
            if (!informe.HayMovimientosInventario)
                hoja.Cell(filaActual++, 1).Value = InformeVista.SinMovimientosInventario;
        }
        else if (informe.Tipo == "agenda") hoja.Cell(filaActual++, 1).Value = informe.AvisoAgenda;
        else if (informe.Tipo == "pagos") hoja.Cell(filaActual++, 1).Value = informe.AvisoPagos;
        else if (informe.Tipo is "lavados" or "visitas") hoja.Cell(filaActual++, 1).Value = informe.AvisoFinalizados;

        hoja.Columns().AdjustToContents(8, 52);
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }

    private static byte[] GenerarPdf(
        InformeVista informe,
        string lavadero,
        string tituloLegible,
        string periodoTexto,
        string generadoPor,
        string generadoArt,
        string[] encabezados,
        string[][] filas,
        int totalPaquetesDemanda)
    {
        var documento = new Document();
        var normal = documento.Styles["Normal"]!;
        normal.Font.Name = "Lato";
        normal.Font.Size = 9;
        normal.Font.Color = TextoOscuro;

        var seccion = documento.AddSection();
        seccion.PageSetup.PageFormat = PageFormat.A4;
        seccion.PageSetup.Orientation = Orientation.Landscape;
        seccion.PageSetup.LeftMargin = Unit.FromCentimeter(1.2);
        seccion.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        seccion.PageSetup.TopMargin = Unit.FromCentimeter(1.4);
        seccion.PageSetup.BottomMargin = Unit.FromCentimeter(1.6);
        seccion.PageSetup.FooterDistance = Unit.FromCentimeter(0.7);

        // Pie de página con branding a la izquierda y numeración a la derecha
        var tablaPie = seccion.Footers.Primary.AddTable();
        tablaPie.Borders.Top.Width = 0.5;
        tablaPie.Borders.Top.Color = BordeGris;
        tablaPie.TopPadding = Unit.FromPoint(4);
        tablaPie.AddColumn(Unit.FromCentimeter(19.0));
        tablaPie.AddColumn(Unit.FromCentimeter(8.3));
        var filaPie = tablaPie.AddRow();
        var pPieIzq = filaPie.Cells[0].AddParagraph($"{lavadero} · {tituloLegible} · Generado por {generadoPor}");
        pPieIzq.Format.Font.Size = 8;
        pPieIzq.Format.Font.Color = TextoSecundario;
        var pPieDer = filaPie.Cells[1].AddParagraph();
        pPieDer.Format.Alignment = ParagraphAlignment.Right;
        pPieDer.Format.Font.Size = 8;
        pPieDer.Format.Font.Color = TextoSecundario;
        pPieDer.AddText("Página ");
        pPieDer.AddPageField();
        pPieDer.AddText(" de ");
        pPieDer.AddNumPagesField();

        // Encabezado formal de documento
        var cabeceraDoc = seccion.AddTable();
        cabeceraDoc.Borders.Bottom.Width = 1.5;
        cabeceraDoc.Borders.Bottom.Color = AzulOperativo;
        cabeceraDoc.BottomPadding = Unit.FromPoint(6);
        cabeceraDoc.AddColumn(Unit.FromCentimeter(18.0));
        cabeceraDoc.AddColumn(Unit.FromCentimeter(9.3));
        var filaCab = cabeceraDoc.AddRow();

        var pLavadero = filaCab.Cells[0].AddParagraph(lavadero);
        pLavadero.Format.Font.Size = 10;
        pLavadero.Format.Font.Bold = true;
        pLavadero.Format.Font.Color = AzulOperativo;
        pLavadero.Format.SpaceAfter = Unit.FromPoint(2);

        var pTitulo = filaCab.Cells[0].AddParagraph(tituloLegible);
        pTitulo.Format.Font.Size = 15;
        pTitulo.Format.Font.Bold = true;
        pTitulo.Format.Font.Color = TextoOscuro;

        var pMeta1 = filaCab.Cells[1].AddParagraph($"Período: {periodoTexto}");
        pMeta1.Format.Alignment = ParagraphAlignment.Right;
        pMeta1.Format.Font.Size = 8.5;
        pMeta1.Format.Font.Bold = true;
        var pMeta2 = filaCab.Cells[1].AddParagraph($"Generado por: {generadoPor}");
        pMeta2.Format.Alignment = ParagraphAlignment.Right;
        pMeta2.Format.Font.Size = 8.5;
        pMeta2.Format.Font.Color = TextoSecundario;
        var pMeta3 = filaCab.Cells[1].AddParagraph($"Emitido: {generadoArt} (ART)");
        pMeta3.Format.Alignment = ParagraphAlignment.Right;
        pMeta3.Format.Font.Size = 8.5;
        pMeta3.Format.Font.Color = TextoSecundario;

        var espaciador = seccion.AddParagraph();
        espaciador.Format.SpaceAfter = Unit.FromPoint(6);

        if (informe.Tipo == "demanda")
        {
            AgregarAvisoPdf(seccion, informe.AvisoDemanda);
            AgregarEncabezadoSeccionPdf(seccion, "Paquetes registrados");
            var colsPaq = new (string, double, ParagraphAlignment)[]
            {
                ("Paquete", 19.0, ParagraphAlignment.Left),
                ("Cantidad", 4.1, ParagraphAlignment.Right),
                ("Proporción", 4.2, ParagraphAlignment.Right)
            };
            var paquetes = informe.Demanda.Paquetes.Select(x => new[]
            {
                x.Nombre,
                x.Cantidad.ToString(CultureInfo.InvariantCulture),
                ReporteFormatoHelper.FormatearPorcentaje(x.Cantidad, totalPaquetesDemanda)
            }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, colsPaq, paquetes, "No hay datos para los filtros seleccionados.");
            AgregarEncabezadoSeccionPdf(seccion, "Servicios realizados");
        }
        else if (informe.Tipo == "agenda") AgregarAvisoPdf(seccion, informe.AvisoAgenda);
        else if (informe.Tipo == "pagos") AgregarAvisoPdf(seccion, informe.AvisoPagos);
        else if (informe.Tipo is "lavados" or "visitas") AgregarAvisoPdf(seccion, informe.AvisoFinalizados);
        else if (informe.Tipo == "inventario")
        {
            AgregarAvisoPdf(seccion, InformeVista.LimitacionInventario);
            if (!informe.HayMovimientosInventario) AgregarAvisoPdf(seccion, InformeVista.SinMovimientosInventario);
        }
        else if (informe.Tipo == "desvios")
        {
            AgregarAvisoPdf(seccion, InformeVista.LimitacionDesvios);
            AgregarEncabezadoSeccionPdf(seccion, "Desvíos de consumo registrados");
            var columnasDesvios = new (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[]
            {
                ("Fecha (ART)", 3.5, ParagraphAlignment.Left),
                ("Referencia", 6.2, ParagraphAlignment.Left),
                ("Insumo", 4.1, ParagraphAlignment.Left),
                ("Esperado", 2.1, ParagraphAlignment.Right),
                ("Real", 2.1, ParagraphAlignment.Right),
                ("Unidad", 1.8, ParagraphAlignment.Left),
                ("Justificación", 7.5, ParagraphAlignment.Left)
            };
            var filasDesvios = informe.Desvios.Select(d => new[]
            {
                ReporteFormatoHelper.FormatearFechaHoraArgentina(d.Fecha),
                !string.IsNullOrWhiteSpace(d.OrdenDescripcion) ? d.OrdenDescripcion : d.Referencia,
                d.Insumo,
                d.Esperado.ToString(CultureInfo.InvariantCulture),
                d.Real.ToString(CultureInfo.InvariantCulture),
                d.Unidad,
                d.Justificacion
            }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, columnasDesvios, filasDesvios, "No hay desvíos registrados para los filtros seleccionados.");
            AgregarEncabezadoSeccionPdf(seccion, "Justificaciones de consumo registradas (desvío no inferido)");
        }

        var columnasPrincipal = informe.Tipo switch
        {
            "demanda" => new (string, double, ParagraphAlignment)[]
            {
                ("Servicio", 19.0, ParagraphAlignment.Left),
                ("Cantidad", 4.1, ParagraphAlignment.Right),
                ("Proporción", 4.2, ParagraphAlignment.Right)
            },
            "agenda" => new (string, double, ParagraphAlignment)[]
            {
                ("Inicio (ART)", 4.0, ParagraphAlignment.Left),
                ("Cliente", 7.5, ParagraphAlignment.Left),
                ("Vehículo", 11.8, ParagraphAlignment.Left),
                ("Estado", 4.0, ParagraphAlignment.Left)
            },
            "pagos" => new (string, double, ParagraphAlignment)[]
            {
                ("Fecha (ART)", 3.8, ParagraphAlignment.Left),
                ("Cliente", 6.2, ParagraphAlignment.Left),
                ("Vehículo", 8.5, ParagraphAlignment.Left),
                ("Medio de pago", 4.8, ParagraphAlignment.Left),
                ("Monto", 4.0, ParagraphAlignment.Right)
            },
            "lavados" => new (string, double, ParagraphAlignment)[]
            {
                ("Vehículo", 9.0, ParagraphAlignment.Left),
                ("Cliente", 6.5, ParagraphAlignment.Left),
                ("Estado", 4.3, ParagraphAlignment.Left),
                ("Finalización (ART)", 4.0, ParagraphAlignment.Left),
                ("Importe", 3.5, ParagraphAlignment.Right)
            },
            "visitas" => new (string, double, ParagraphAlignment)[]
            {
                ("Cliente", 6.8, ParagraphAlignment.Left),
                ("Visitas", 2.2, ParagraphAlignment.Right),
                ("Vehículo", 10.0, ParagraphAlignment.Left),
                ("Estado", 4.3, ParagraphAlignment.Left),
                ("Finalización (ART)", 4.0, ParagraphAlignment.Left)
            },
            "consumo" => new (string, double, ParagraphAlignment)[]
            {
                ("Vehículo / Orden", 7.5, ParagraphAlignment.Left),
                ("Servicio", 6.8, ParagraphAlignment.Left),
                ("Insumo", 7.0, ParagraphAlignment.Left),
                ("Cantidad", 3.0, ParagraphAlignment.Right),
                ("Unidad", 3.0, ParagraphAlignment.Left)
            },
            "desvios" => new (string, double, ParagraphAlignment)[]
            {
                ("Fecha (ART)", 3.5, ParagraphAlignment.Left),
                ("Referencia", 6.5, ParagraphAlignment.Left),
                ("Insumo", 4.5, ParagraphAlignment.Left),
                ("Cantidad", 2.3, ParagraphAlignment.Right),
                ("Unidad", 2.0, ParagraphAlignment.Left),
                ("Justificación", 8.5, ParagraphAlignment.Left)
            },
            _ => new (string, double, ParagraphAlignment)[]
            {
                ("Insumo", 8.3, ParagraphAlignment.Left),
                ("Unidad", 3.0, ParagraphAlignment.Left),
                ("Saldo inicial", 4.0, ParagraphAlignment.Right),
                ("Entradas", 4.0, ParagraphAlignment.Right),
                ("Salidas", 4.0, ParagraphAlignment.Right),
                ("Saldo final", 4.0, ParagraphAlignment.Right)
            }
        };

        var filasPdf = informe.Tipo == "pagos"
            ? informe.Pagos.Select(x => new[]
            {
                ReporteFormatoHelper.FormatearFechaHoraArgentina(x.Fecha),
                EtiquetaCliente(x.ClienteNombre),
                EtiquetaVehiculo(x.VehiculoDescripcion, x.Orden),
                x.Medio,
                ReporteFormatoHelper.FormatearMoneda(x.Monto)
            }).ToArray()
            : filas;

        string[]? filaTotal = informe.Tipo == "pagos" && informe.Pagos.Length > 0
            ? ["", "", "", $"Total ({informe.Pagos.Length} pagos)", ReporteFormatoHelper.FormatearMoneda(informe.Pagos.Sum(p => p.Monto))]
            : null;

        AgregarTablaEstilizadaPdf(seccion, columnasPrincipal, filasPdf, "No hay datos para los filtros seleccionados.", filaTotal);

        if (informe.Tipo == "demanda")
        {
            AgregarEncabezadoSeccionPdf(seccion, "Detalle por orden");
            var columnasDetalle = new (string, double, ParagraphAlignment)[]
            {
                ("Vehículo / Orden", 8.5, ParagraphAlignment.Left),
                ("Cliente", 6.0, ParagraphAlignment.Left),
                ("Categoría", 3.2, ParagraphAlignment.Left),
                ("Ítem", 7.0, ParagraphAlignment.Left),
                ("Cantidad", 2.6, ParagraphAlignment.Right)
            };
            var detalle = informe.Demanda.Detalle.Select(x => new[]
            {
                EtiquetaVehiculo(x.VehiculoDescripcion, x.LavadoId),
                EtiquetaCliente(x.ClienteNombre),
                x.Categoria,
                !string.IsNullOrWhiteSpace(x.ItemNombre) ? x.ItemNombre : x.ItemId,
                x.Cantidad.ToString(CultureInfo.InvariantCulture)
            }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, columnasDetalle, detalle, "No hay datos para los filtros seleccionados.");
        }

        var renderer = new PdfDocumentRenderer { Document = documento };
        renderer.RenderDocument();
        using var pdf = new MemoryStream();
        renderer.PdfDocument.Save(pdf, false);
        return pdf.ToArray();
    }

    private static void AgregarAvisoPdf(Section seccion, string texto)
    {
        var p = seccion.AddParagraph(texto);
        p.Format.Font.Size = 8;
        p.Format.Font.Color = Color.FromRgb(146, 64, 14);
        p.Format.Shading.Color = Color.FromRgb(254, 243, 199);
        p.Format.Borders.Width = 0.5;
        p.Format.Borders.Color = Color.FromRgb(252, 211, 77);
        p.Format.Borders.DistanceFromTop = Unit.FromPoint(4);
        p.Format.Borders.DistanceFromBottom = Unit.FromPoint(4);
        p.Format.Borders.DistanceFromLeft = Unit.FromPoint(6);
        p.Format.Borders.DistanceFromRight = Unit.FromPoint(6);
        p.Format.SpaceAfter = Unit.FromPoint(6);
    }

    private static void AgregarEncabezadoSeccionPdf(Section seccion, string texto)
    {
        var p = seccion.AddParagraph(texto);
        p.Format.Font.Size = 11;
        p.Format.Font.Bold = true;
        p.Format.Font.Color = TextoOscuro;
        p.Format.SpaceBefore = Unit.FromPoint(8);
        p.Format.SpaceAfter = Unit.FromPoint(4);
        p.Format.KeepWithNext = true;
    }

    private static void AgregarTablaEstilizadaPdf(
        Section seccion,
        (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[] columnas,
        string[][] filas,
        string mensajeVacio,
        string[]? filaTotal = null)
    {
        var tabla = seccion.AddTable();
        tabla.Borders.Width = 0.5;
        tabla.Borders.Color = BordeGris;
        tabla.TopPadding = Unit.FromPoint(4);
        tabla.BottomPadding = Unit.FromPoint(4);
        tabla.LeftPadding = Unit.FromPoint(5);
        tabla.RightPadding = Unit.FromPoint(5);

        foreach (var (_, anchoCm, _) in columnas)
            tabla.AddColumn(Unit.FromCentimeter(anchoCm));

        var cabecera = tabla.AddRow();
        cabecera.HeadingFormat = true;
        cabecera.Shading.Color = AzulClaro;
        cabecera.Borders.Bottom.Width = 1;
        cabecera.Borders.Bottom.Color = AzulOperativo;
        cabecera.Format.Font.Bold = true;
        cabecera.Format.Font.Size = 8.5;
        cabecera.Format.Font.Color = TextoOscuro;
        for (var i = 0; i < columnas.Length; i++)
        {
            cabecera.Cells[i].Format.Alignment = columnas[i].Alineacion;
            cabecera.Cells[i].AddParagraph(columnas[i].Titulo);
        }

        if (filas.Length == 0)
        {
            var filaVacia = tabla.AddRow();
            filaVacia.Cells[0].MergeRight = columnas.Length - 1;
            filaVacia.Cells[0].Format.Alignment = ParagraphAlignment.Center;
            filaVacia.Cells[0].Format.Font.Italic = true;
            filaVacia.Cells[0].Format.Font.Color = TextoSecundario;
            filaVacia.Cells[0].AddParagraph(mensajeVacio);
            return;
        }

        for (var r = 0; r < filas.Length; r++)
        {
            var filaPdf = tabla.AddRow();
            if (r % 2 == 1)
                filaPdf.Shading.Color = FondoZebra;
            for (var i = 0; i < columnas.Length && i < filas[r].Length; i++)
            {
                filaPdf.Cells[i].Format.Alignment = columnas[i].Alineacion;
                filaPdf.Cells[i].AddParagraph(AjustarTextoLargo(filas[r][i]));
            }
        }

        if (filaTotal != null)
        {
            var tot = tabla.AddRow();
            tot.Shading.Color = AzulClaro;
            tot.Format.Font.Bold = true;
            tot.Format.Font.Size = 8.5;
            for (var i = 0; i < columnas.Length && i < filaTotal.Length; i++)
            {
                tot.Cells[i].Format.Alignment = columnas[i].Alineacion;
                tot.Cells[i].AddParagraph(filaTotal[i]);
            }
        }
    }

    private static string AjustarTextoLargo(string? texto)
    {
        if (string.IsNullOrEmpty(texto) || texto.Length <= 24)
            return texto ?? string.Empty;
        var partes = texto.Split(' ');
        for (var i = 0; i < partes.Length; i++)
        {
            if (partes[i].Length <= 24) continue;
            var sb = new System.Text.StringBuilder(partes[i].Length + 8);
            var run = 0;
            foreach (var ch in partes[i])
            {
                sb.Append(ch);
                run++;
                if ((ch is '_' or '-' or '/' && run >= 8) || run >= 24)
                {
                    sb.Append('\u200B');
                    run = 0;
                }
            }
            partes[i] = sb.ToString();
        }
        return string.Join(' ', partes);
    }
}
