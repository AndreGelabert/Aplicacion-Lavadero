using ClosedXML.Excel;
using Firebase.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using System.Globalization;

namespace Firebase.Services;

public sealed class ExportacionInformesService
{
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

    public byte[] Generar(InformeVista informe, string formato)
    {
        string[] encabezados = informe.Tipo == "demanda" ? ["ID", "Nombre", "Cantidad"] : informe.Tipo == "agenda" ? ["Turno ID", "Inicio (UTC)", "Estado actual"] : informe.Tipo == "pagos" ? ["Orden", "Pago ID", "Fecha (UTC)", "Medio", "Monto"] : informe.Tipo == "lavados" ? ["Orden", "Estado", "Cliente ID", "Finalización (UTC)"] : informe.Tipo == "visitas" ? ["Cliente ID", "Visitas", "Orden", "Estado", "Finalización (UTC)"] : informe.Tipo == "consumo" ? ["Orden", "Servicio", "Insumo", "Cantidad", "Unidad"] : informe.Tipo == "desvios" ? ["Fecha (UTC)", "Referencia", "Insumo", "Cantidad", "Unidad", "Justificación"] : ["Insumo", "Unidad", "Saldo inicial", "Entradas", "Salidas", "Saldo final"];
        var filas = informe.Tipo == "demanda" ? informe.Demanda.Servicios.Select(x => new[] { x.Id, x.Nombre, x.Cantidad.ToString(CultureInfo.InvariantCulture) }).ToArray()
            : informe.Tipo == "agenda" ? informe.Turnos.Select(x => new[] { x.Id, x.Inicio.ToString("yyyy-MM-dd HH:mm:ss"), x.Estado }).ToArray()
            : informe.Tipo == "pagos" ? informe.Pagos.Select(x => new[] { x.Orden, x.Id, x.Fecha.ToString("yyyy-MM-dd HH:mm:ss"), x.Medio, x.Monto.ToString(CultureInfo.InvariantCulture) }).ToArray()
            : informe.Tipo == "lavados" ? informe.Lavados.Select(x => new[] { x.Orden, x.Estado, string.IsNullOrWhiteSpace(x.ClienteId) ? "Desconocido" : x.ClienteId, x.Fecha.ToString("yyyy-MM-dd HH:mm:ss") }).ToArray()
            : informe.Tipo == "visitas" ? informe.Visitas.SelectMany(x => informe.Lavados.Where(l => l.ClienteId == x.ClienteId).Select(l => new[] { x.ClienteId, x.Cantidad.ToString(CultureInfo.InvariantCulture), l.Orden, l.Estado, l.Fecha.ToString("yyyy-MM-dd HH:mm:ss") })).ToArray()
            : informe.Tipo == "consumo"
            ? informe.Consumos.Select(x => new[] { x.Orden, x.Servicio, x.Insumo, x.Cantidad.ToString(CultureInfo.InvariantCulture), x.Unidad }).ToArray()
            : informe.Tipo == "desvios" ? informe.Justificaciones.Select(x => new[] { x.Fecha.ToString("yyyy-MM-dd HH:mm:ss"), x.Referencia, x.Insumo, x.Cantidad.ToString(CultureInfo.InvariantCulture), x.Unidad, x.Justificacion }).ToArray()
            : informe.Balances.Select(x => new[] { x.Insumo, x.Unidad, x.Inicial?.ToString(CultureInfo.InvariantCulture) ?? "Desconocido", x.Entradas.ToString(CultureInfo.InvariantCulture), x.Salidas.ToString(CultureInfo.InvariantCulture), x.Final?.ToString(CultureInfo.InvariantCulture) ?? "Desconocido" }).ToArray();
        var titulo = $"Informe {(informe.Tipo == "desvios" ? "Desvíos confirmados y justificaciones de consumo" : informe.Tipo)} — {informe.Desde:dd/MM/yyyy} a {informe.Hasta:dd/MM/yyyy}";
        if (formato == "excel")
        {
            using var libro = new XLWorkbook();
            var hoja = libro.Worksheets.Add("Informe");
            hoja.Cell(1, 1).Value = titulo;
            if (informe.Tipo == "desvios")
            {
                hoja.Cell(2, 1).Value = InformeVista.LimitacionDesvios;
                var fila = 3;
                hoja.Cell(fila++, 1).Value = "Desvíos de consumo registrados";
                var cabeceras = new[] { "Fecha (UTC)", "Referencia", "Insumo", "Esperado", "Real", "Unidad", "Justificación" };
                for (var i = 0; i < cabeceras.Length; i++) hoja.Cell(fila, i + 1).Value = cabeceras[i];
                if (informe.Desvios.Length == 0) hoja.Cell(fila + 1, 1).Value = "No hay desvíos registrados para los filtros seleccionados.";
                foreach (var d in informe.Desvios)
                {
                    fila++;
                    hoja.Cell(fila, 1).Value = d.Fecha.ToString("yyyy-MM-dd HH:mm:ss"); hoja.Cell(fila, 2).Value = d.Referencia;
                    hoja.Cell(fila, 3).Value = d.Insumo; hoja.Cell(fila, 4).Value = (double)d.Esperado; hoja.Cell(fila, 5).Value = (double)d.Real;
                    hoja.Cell(fila, 6).Value = d.Unidad; hoja.Cell(fila, 7).Value = d.Justificacion;
                }
            }
            if (informe.Tipo == "demanda")
            {
                hoja.Cell(2, 1).Value = informe.AvisoDemanda;
                hoja.Cell(3, 1).Value = "Paquetes registrados";
                for (var i = 0; i < encabezados.Length; i++) hoja.Cell(4, i + 1).Value = encabezados[i];
                if (informe.Demanda.Paquetes.Length == 0) hoja.Cell(5, 1).Value = "No hay datos para los filtros seleccionados.";
                for (var i = 0; i < informe.Demanda.Paquetes.Length; i++)
                {
                    var item = informe.Demanda.Paquetes[i];
                    hoja.Cell(5 + i, 1).Value = item.Id; hoja.Cell(5 + i, 2).Value = item.Nombre; hoja.Cell(5 + i, 3).Value = item.Cantidad;
                }
            }
            var inicio = informe.Tipo == "desvios" ? 6 + Math.Max(1, informe.Desvios.Length) : informe.Tipo == "demanda" ? 5 + Math.Max(1, informe.Demanda.Paquetes.Length) : 2;
            if (informe.Tipo == "demanda") hoja.Cell(inicio++, 1).Value = "Servicios realizados";
            if (informe.Tipo == "desvios") hoja.Cell(inicio++, 1).Value = "Justificaciones de consumo registradas (desvío no inferido)";
            for (var i = 0; i < encabezados.Length; i++) hoja.Cell(inicio, i + 1).Value = encabezados[i];
            for (var f = 0; f < filas.Length; f++)
                for (var c = 0; c < encabezados.Length; c++)
                {
                    var numerico = informe.Tipo == "demanda" ? c == 2 : informe.Tipo == "inventario" ? c >= 2 : informe.Tipo == "visitas" ? c == 1 : informe.Tipo == "pagos" ? c == 4 : informe.Tipo is "consumo" or "desvios" && c == 3;
                    if (numerico && double.TryParse(filas[f][c], NumberStyles.Number, CultureInfo.InvariantCulture, out var numero)) hoja.Cell(f + inicio + 1, c + 1).Value = numero;
                    else hoja.Cell(f + inicio + 1, c + 1).Value = filas[f][c];
                }
            if (filas.Length == 0) hoja.Cell(inicio + 1, 1).Value = "No hay datos para los filtros seleccionados.";
            if (informe.Tipo == "demanda")
            {
                var fila = inicio + Math.Max(1, filas.Length) + 1;
                hoja.Cell(fila++, 1).Value = "Detalle por orden";
                var columnas = new[] { "Orden ID", "Categoría", "Item ID", "Cantidad" };
                for (var i = 0; i < columnas.Length; i++) hoja.Cell(fila, i + 1).Value = columnas[i];
                if (informe.Demanda.Detalle.Length == 0) hoja.Cell(fila + 1, 1).Value = "No hay datos para los filtros seleccionados.";
                foreach (var detalle in informe.Demanda.Detalle)
                {
                    fila++;
                    hoja.Cell(fila, 1).Value = detalle.LavadoId; hoja.Cell(fila, 2).Value = detalle.Categoria;
                    hoja.Cell(fila, 3).Value = detalle.ItemId; hoja.Cell(fila, 4).Value = detalle.Cantidad;
                }
            }
            if (informe.Tipo == "inventario")
            {
                var advertencia = inicio + filas.Length + (filas.Length == 0 ? 2 : 1);
                hoja.Cell(advertencia++, 1).Value = InformeVista.LimitacionInventario;
                if (!informe.HayMovimientosInventario) hoja.Cell(advertencia, 1).Value = InformeVista.SinMovimientosInventario;
            }
            if (informe.Tipo == "agenda") hoja.Cell(inicio + filas.Length + (filas.Length == 0 ? 2 : 1), 1).Value = informe.AvisoAgenda;
            if (informe.Tipo == "pagos") hoja.Cell(inicio + filas.Length + (filas.Length == 0 ? 2 : 1), 1).Value = informe.AvisoPagos;
            if (informe.Tipo is "lavados" or "visitas") hoja.Cell(inicio + filas.Length + (filas.Length == 0 ? 2 : 1), 1).Value = informe.AvisoFinalizados;
            using var salida = new MemoryStream();
            libro.SaveAs(salida);
            return salida.ToArray();
        }
        if (formato != "pdf") throw new ArgumentException("Formato no válido.", nameof(formato));
        var documento = new Document();
        var normal = documento.Styles["Normal"]!;
        normal.Font.Name = "Lato";
        normal.Font.Size = 9;
        normal.Font.Color = Color.FromRgb(31, 41, 55);

        var seccion = documento.AddSection();
        seccion.PageSetup.PageFormat = PageFormat.A4;
        seccion.PageSetup.Orientation = Orientation.Landscape;
        seccion.PageSetup.LeftMargin = Unit.FromCentimeter(1.2);
        seccion.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        seccion.PageSetup.TopMargin = Unit.FromCentimeter(1.5);
        seccion.PageSetup.BottomMargin = Unit.FromCentimeter(1.5);
        seccion.PageSetup.FooterDistance = Unit.FromCentimeter(0.7);

        var pie = seccion.Footers.Primary.AddParagraph();
        pie.Format.Alignment = ParagraphAlignment.Right;
        pie.Format.Font.Size = 8;
        pie.Format.Font.Color = Color.FromRgb(107, 114, 128);
        pie.AddText("Página ");
        pie.AddPageField();
        pie.AddText(" de ");
        pie.AddNumPagesField();

        var pTitulo = seccion.AddParagraph(titulo);
        pTitulo.Format.Font.Size = 14;
        pTitulo.Format.Font.Bold = true;
        pTitulo.Format.Font.Color = Color.FromRgb(17, 24, 39);
        pTitulo.Format.SpaceAfter = Unit.FromPoint(2);

        var pSubtitulo = seccion.AddParagraph($"Generado: {DateTime.Now:dd/MM/yyyy HH:mm}");
        pSubtitulo.Format.Font.Size = 8.5;
        pSubtitulo.Format.Font.Color = Color.FromRgb(107, 114, 128);
        pSubtitulo.Format.SpaceAfter = Unit.FromPoint(8);

        if (informe.Tipo == "demanda")
        {
            AgregarAvisoPdf(seccion, informe.AvisoDemanda);
            AgregarEncabezadoSeccionPdf(seccion, "Paquetes registrados");
            var columnasDemanda = encabezados.Select(x => (x, 9.0, ParagraphAlignment.Left)).ToArray();
            var paquetes = informe.Demanda.Paquetes.Select(x => new[] { x.Id, x.Nombre, x.Cantidad.ToString(CultureInfo.InvariantCulture) }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, columnasDemanda, paquetes, "No hay datos para los filtros seleccionados.");
            AgregarEncabezadoSeccionPdf(seccion, "Servicios realizados");
        }
        if (informe.Tipo == "agenda") AgregarAvisoPdf(seccion, informe.AvisoAgenda);
        if (informe.Tipo == "pagos") AgregarAvisoPdf(seccion, informe.AvisoPagos);
        if (informe.Tipo is "lavados" or "visitas") AgregarAvisoPdf(seccion, informe.AvisoFinalizados);
        if (informe.Tipo == "inventario")
        {
            AgregarAvisoPdf(seccion, InformeVista.LimitacionInventario);
            if (!informe.HayMovimientosInventario) AgregarAvisoPdf(seccion, InformeVista.SinMovimientosInventario);
        }
        if (informe.Tipo == "desvios")
        {
            AgregarAvisoPdf(seccion, InformeVista.LimitacionDesvios);
            AgregarEncabezadoSeccionPdf(seccion, "Desvíos de consumo registrados");
            var columnasDesvios = new (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[]
            {
                ("Fecha (UTC)", 3.6, ParagraphAlignment.Left),
                ("Referencia", 5.2, ParagraphAlignment.Left),
                ("Insumo", 4.2, ParagraphAlignment.Left),
                ("Esperado", 2.2, ParagraphAlignment.Left),
                ("Real", 2.2, ParagraphAlignment.Left),
                ("Unidad", 1.9, ParagraphAlignment.Left),
                ("Justificación", 7.7, ParagraphAlignment.Left)
            };
            var filasDesvios = informe.Desvios.Select(d => new[]
            {
                d.Fecha.ToString("yyyy-MM-dd HH:mm:ss"),
                d.Referencia,
                d.Insumo,
                d.Esperado.ToString(CultureInfo.InvariantCulture),
                d.Real.ToString(CultureInfo.InvariantCulture),
                d.Unidad,
                d.Justificacion
            }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, columnasDesvios, filasDesvios, "No hay desvíos registrados para los filtros seleccionados.");
            AgregarEncabezadoSeccionPdf(seccion, "Justificaciones de consumo registradas (desvío no inferido)");
        }

        var columnasPrincipal = informe.Tipo is "lavados" or "visitas" or "pagos" or "agenda" or "demanda"
            ? encabezados.Select(x => (x, 27.0 / encabezados.Length, ParagraphAlignment.Left)).ToArray()
            : informe.Tipo == "consumo"
            ? new (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[]
            {
                ("Orden", 6.5, ParagraphAlignment.Left),
                ("Servicio", 7.0, ParagraphAlignment.Left),
                ("Insumo", 7.5, ParagraphAlignment.Left),
                ("Cantidad", 3.0, ParagraphAlignment.Right),
                ("Unidad", 3.0, ParagraphAlignment.Left)
            }
            : informe.Tipo == "desvios"
                ? new (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[]
                {
                    ("Fecha (UTC)", 3.6, ParagraphAlignment.Left),
                    ("Referencia", 5.8, ParagraphAlignment.Left),
                    ("Insumo", 4.5, ParagraphAlignment.Left),
                    ("Cantidad", 2.3, ParagraphAlignment.Right),
                    ("Unidad", 2.0, ParagraphAlignment.Left),
                    ("Justificación", 8.8, ParagraphAlignment.Left)
                }
                : new (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[]
                {
                    ("Insumo", 8.0, ParagraphAlignment.Left),
                    ("Unidad", 3.0, ParagraphAlignment.Left),
                    ("Saldo inicial", 4.0, ParagraphAlignment.Right),
                    ("Entradas", 4.0, ParagraphAlignment.Right),
                    ("Salidas", 4.0, ParagraphAlignment.Right),
                    ("Saldo final", 4.0, ParagraphAlignment.Right)
                };

        AgregarTablaEstilizadaPdf(seccion, columnasPrincipal, filas, "No hay datos para los filtros seleccionados.");
        if (informe.Tipo == "demanda")
        {
            AgregarEncabezadoSeccionPdf(seccion, "Detalle por orden");
            var columnas = new[] { "Orden ID", "Categoría", "Item ID", "Cantidad" }.Select(x => (x, 6.75, ParagraphAlignment.Left)).ToArray();
            var detalle = informe.Demanda.Detalle.Select(x => new[] { x.LavadoId, x.Categoria, x.ItemId, x.Cantidad.ToString(CultureInfo.InvariantCulture) }).ToArray();
            AgregarTablaEstilizadaPdf(seccion, columnas, detalle, "No hay datos para los filtros seleccionados.");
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
        p.Format.Font.Size = 8.5;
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
        p.Format.Font.Color = Color.FromRgb(17, 24, 39);
        p.Format.SpaceBefore = Unit.FromPoint(8);
        p.Format.SpaceAfter = Unit.FromPoint(4);
        p.Format.KeepWithNext = true;
    }

    private static void AgregarTablaEstilizadaPdf(
        Section seccion,
        (string Titulo, double AnchoCm, ParagraphAlignment Alineacion)[] columnas,
        string[][] filas,
        string mensajeVacio)
    {
        var tabla = seccion.AddTable();
        tabla.Borders.Width = 0.5;
        tabla.Borders.Color = Color.FromRgb(209, 213, 219);
        tabla.TopPadding = Unit.FromPoint(4);
        tabla.BottomPadding = Unit.FromPoint(4);
        tabla.LeftPadding = Unit.FromPoint(5);
        tabla.RightPadding = Unit.FromPoint(5);

        foreach (var (_, anchoCm, _) in columnas)
            tabla.AddColumn(Unit.FromCentimeter(anchoCm));

        var cabecera = tabla.AddRow();
        cabecera.HeadingFormat = true;
        cabecera.Shading.Color = Color.FromRgb(243, 244, 246);
        cabecera.Format.Font.Bold = true;
        cabecera.Format.Font.Size = 8.5;
        cabecera.Format.Font.Color = Color.FromRgb(31, 41, 55);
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
            filaVacia.Cells[0].Format.Font.Color = Color.FromRgb(107, 114, 128);
            filaVacia.Cells[0].AddParagraph(mensajeVacio);
            return;
        }

        for (var r = 0; r < filas.Length; r++)
        {
            var filaPdf = tabla.AddRow();
            if (r % 2 == 1)
                filaPdf.Shading.Color = Color.FromRgb(249, 250, 251);
            for (var i = 0; i < columnas.Length && i < filas[r].Length; i++)
            {
                filaPdf.Cells[i].Format.Alignment = columnas[i].Alineacion;
                filaPdf.Cells[i].AddParagraph(AjustarTextoLargo(filas[r][i]));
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
