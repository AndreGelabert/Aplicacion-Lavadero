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
        string[] encabezados = informe.Tipo == "consumo" ? ["Orden", "Servicio", "Insumo", "Cantidad", "Unidad"] : informe.Tipo == "desvios" ? ["Fecha (UTC)", "Referencia", "Insumo", "Cantidad", "Unidad", "Justificación"] : ["Insumo", "Unidad", "Saldo inicial", "Entradas", "Salidas", "Saldo final"];
        var filas = informe.Tipo == "consumo"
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
            var inicio = informe.Tipo == "desvios" ? 6 + Math.Max(1, informe.Desvios.Length) : 2;
            if (informe.Tipo == "desvios") hoja.Cell(inicio++, 1).Value = "Justificaciones de consumo registradas (desvío no inferido)";
            for (var i = 0; i < encabezados.Length; i++) hoja.Cell(inicio, i + 1).Value = encabezados[i];
            for (var f = 0; f < filas.Length; f++)
                for (var c = 0; c < encabezados.Length; c++)
                {
                    var numerico = informe.Tipo == "inventario" ? c >= 2 : c == 3;
                    if (numerico && double.TryParse(filas[f][c], NumberStyles.Number, CultureInfo.InvariantCulture, out var numero)) hoja.Cell(f + inicio + 1, c + 1).Value = numero;
                    else hoja.Cell(f + inicio + 1, c + 1).Value = filas[f][c];
                }
            if (filas.Length == 0) hoja.Cell(inicio + 1, 1).Value = "No hay datos para los filtros seleccionados.";
            if (informe.Tipo == "inventario")
            {
                var advertencia = inicio + filas.Length + (filas.Length == 0 ? 2 : 1);
                hoja.Cell(advertencia++, 1).Value = InformeVista.LimitacionInventario;
                if (!informe.HayMovimientosInventario) hoja.Cell(advertencia, 1).Value = InformeVista.SinMovimientosInventario;
            }
            using var salida = new MemoryStream();
            libro.SaveAs(salida);
            return salida.ToArray();
        }
        if (formato != "pdf") throw new ArgumentException("Formato no válido.", nameof(formato));
        var documento = new Document();
        documento.Styles["Normal"]!.Font.Name = "Lato";
        var seccion = documento.AddSection();
        seccion.PageSetup.Orientation = Orientation.Landscape;
        seccion.AddParagraph(titulo).Format.Font.Size = 16;
        if (informe.Tipo == "inventario")
        {
            seccion.AddParagraph(InformeVista.LimitacionInventario);
            if (!informe.HayMovimientosInventario) seccion.AddParagraph(InformeVista.SinMovimientosInventario);
        }
        if (informe.Tipo == "desvios") seccion.AddParagraph(InformeVista.LimitacionDesvios);
        if (informe.Tipo == "desvios")
        {
            seccion.AddParagraph("Desvíos de consumo registrados");
            var tablaDesvios = seccion.AddTable();
            foreach (var _ in Enumerable.Range(0, 7)) tablaDesvios.AddColumn(Unit.FromCentimeter(3.5));
            var cabeceraDesvios = tablaDesvios.AddRow();
            var cabeceras = new[] { "Fecha (UTC)", "Referencia", "Insumo", "Esperado", "Real", "Unidad", "Justificación" };
            for (var i = 0; i < cabeceras.Length; i++) cabeceraDesvios.Cells[i].AddParagraph(cabeceras[i]);
            if (informe.Desvios.Length == 0) seccion.AddParagraph("No hay desvíos registrados para los filtros seleccionados.");
            foreach (var d in informe.Desvios)
            {
                var fila = tablaDesvios.AddRow();
                var valores = new[] { d.Fecha.ToString("yyyy-MM-dd HH:mm:ss"), d.Referencia, d.Insumo, d.Esperado.ToString(CultureInfo.InvariantCulture), d.Real.ToString(CultureInfo.InvariantCulture), d.Unidad, d.Justificacion };
                for (var i = 0; i < valores.Length; i++) fila.Cells[i].AddParagraph(valores[i]);
            }
        }
        if (informe.Tipo == "desvios") seccion.AddParagraph("Justificaciones de consumo registradas (desvío no inferido)");
        var tabla = seccion.AddTable();
        foreach (var _ in encabezados) tabla.AddColumn(Unit.FromCentimeter(4));
        var cabecera = tabla.AddRow();
        for (var i = 0; i < encabezados.Length; i++) cabecera.Cells[i].AddParagraph(encabezados[i]);
        foreach (var fila in filas)
        {
            var filaPdf = tabla.AddRow();
            for (var i = 0; i < fila.Length; i++) filaPdf.Cells[i].AddParagraph(fila[i]);
        }
        if (filas.Length == 0) seccion.AddParagraph("No hay datos para los filtros seleccionados.");
        var renderer = new PdfDocumentRenderer { Document = documento };
        renderer.RenderDocument();
        using var pdf = new MemoryStream();
        renderer.PdfDocument.Save(pdf, false);
        return pdf.ToArray();
    }
}
