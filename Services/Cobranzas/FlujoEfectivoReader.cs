using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Spagoszohobook.Services.Cobranzas;

public sealed record CobranzaImportada(int Fila, DateOnly? Fecha, string Voucher, string Operacion,
    string Cliente, string Documento, string Cuenta, string Moneda, decimal Importe, string Observacion)
{
    public bool EsValida => Observacion.Length == 0;
    public string? VoucherUrl { get; init; }
    public string? VoucherArchivo { get; init; }
    public string? VoucherDriveId { get; init; }
    public string? VoucherItemId { get; init; }
    public string? Identificacion { get; init; }
}

public sealed class FlujoEfectivoReader
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const int MaxRows = 20000;
    private const long MaxXmlBytes = 25 * 1024 * 1024;

    public IReadOnlyList<CobranzaImportada> Read(Stream source)
    {
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var workbook = Load(archive, "xl/workbook.xml");
        var sheet = workbook.Descendants(Main + "sheet").FirstOrDefault(x =>
            string.Equals((string?)x.Attribute("name"), "Tabla_FlujoEfectivoXENTIC", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("El Excel no contiene la hoja Tabla_FlujoEfectivoXENTIC.");
        var relationshipId = (string?)sheet.Attribute(Rel + "id")
            ?? throw new InvalidDataException("No se pudo localizar la hoja de flujo de efectivo.");
        var relationships = Load(archive, "xl/_rels/workbook.xml.rels");
        var target = relationships.Descendants().FirstOrDefault(x => (string?)x.Attribute("Id") == relationshipId)?
            .Attribute("Target")?.Value ?? throw new InvalidDataException("La hoja no tiene una relación válida.");
        var sheetPath = ResolveSheetPath(target);
        var shared = ReadSharedStrings(archive);
        var worksheet = Load(archive, sheetPath);
        var rows = worksheet.Descendants(Main + "sheetData").Elements(Main + "row").ToArray();
        return ReadRows(rows, shared);
    }

    // Graph devuelve valores de celda sin descargar el archivo ni usar enlaces temporales.
    public IReadOnlyList<CobranzaImportada> ReadGraphRange(JsonElement range)
    {
        var values = range.GetProperty("values");
        if (values.GetArrayLength() > MaxRows) throw new InvalidDataException("El Excel tiene demasiadas filas.");
        if (range.GetProperty("rowIndex").GetInt32() != 0 || range.GetProperty("columnIndex").GetInt32() != 0)
            throw new InvalidDataException("El rango debe comenzar en A1.");
        var hasText = range.TryGetProperty("text", out var text);
        var rows = new List<XElement>();
        var rowIndex = 0;
        foreach (var source in values.EnumerateArray())
        {
            var row = new XElement(Main + "row", new XAttribute("r", rowIndex + 1));
            var column = 0;
            foreach (var value in source.EnumerateArray())
            {
                if (column >= 17) break;
                var cellValue = value.ValueKind is JsonValueKind.Null ? "" : value.ToString();
                // Operaciones y documentos pueden tener ceros iniciales definidos por el formato.
                if (hasText && column is 6 or 9 or 16 && rowIndex < text.GetArrayLength()
                    && column < text[rowIndex].GetArrayLength())
                    cellValue = text[rowIndex][column].GetString() ?? cellValue;
                row.Add(new XElement(Main + "c", new XAttribute("r", $"{(char)('A' + column)}{rowIndex + 1}"),
                    new XAttribute("t", "inlineStr"), new XElement(Main + "is", new XElement(Main + "t", cellValue))));
                column++;
            }
            rows.Add(row);
            rowIndex++;
        }
        return ReadRows(rows.ToArray(), []);
    }

    private static IReadOnlyList<CobranzaImportada> ReadRows(XElement[] rows, IReadOnlyList<string> shared)
    {
        if (rows.Length > MaxRows) throw new InvalidDataException("El Excel tiene demasiadas filas.");
        if (rows.Length == 0) throw new InvalidDataException("La hoja de flujo está vacía.");
        var header = Cells(rows[0], shared);
        RequireHeader(header, "A", "Fecha de operación");
        RequireHeader(header, "G", "Numero de operación");
        RequireHeader(header, "H", "Cliente/Proveedor");
        RequireHeader(header, "J", "Número de documento");
        RequireHeader(header, "Q", "Número de voucher");

        var result = new List<CobranzaImportada>();
        foreach (var row in rows.Skip(1))
        {
            var cells = Cells(row, shared);
            string V(string column) => cells.GetValueOrDefault(column, "").Trim();
            var rubro = V("L");
            var national = Number(V("D"));
            var foreign = Number(V("E"));
            // Otros ingresos (traspasos, préstamos, etc.) no corresponden a facturas de clientes.
            if (!rubro.Contains("cobranza", StringComparison.OrdinalIgnoreCase))
                continue;
            var issues = new List<string>();
            if (national > 0 && foreign > 0) issues.Add("Hay importes positivos en MN y ME");
            if (national <= 0 && foreign <= 0) issues.Add("Falta un importe positivo");
            if (V("H").Length == 0) issues.Add("Falta cliente");
            if (V("J").Length == 0) issues.Add("Falta número de documento");
            if (V("Q").Length == 0) issues.Add("Falta voucher");
            if (V("G").Length == 0) issues.Add("Falta operación bancaria");
            var date = ParseDate(V("A"));
            if (date is null) issues.Add("Fecha de operación inválida");
            var rowNumber = int.TryParse((string?)row.Attribute("r"), out var n) ? n : result.Count + 2;
            result.Add(new CobranzaImportada(rowNumber, date, V("Q"), V("G"), V("H"), V("J"), V("K"),
                national > 0 ? "PEN" : "USD", national > 0 ? national : foreign, string.Join("; ", issues)));
        }
        return result;
    }

    private static Dictionary<string, string> Cells(XElement row, IReadOnlyList<string> shared)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in row.Elements(Main + "c"))
        {
            var reference = (string?)cell.Attribute("r") ?? "";
            var column = new string(reference.TakeWhile(char.IsLetter).ToArray());
            if (column.Length == 0) continue;
            var value = (string?)cell.Element(Main + "v") ?? "";
            if ((string?)cell.Attribute("t") == "s" && int.TryParse(value, out var index)
                && index >= 0 && index < shared.Count) value = shared[index];
            if ((string?)cell.Attribute("t") == "inlineStr")
                value = string.Concat(cell.Element(Main + "is")?.Descendants(Main + "t").Select(x => x.Value) ?? []);
            result[column] = value;
        }
        return result;
    }

    private static IReadOnlyList<string> ReadSharedStrings(ZipArchive archive)
    {
        if (archive.GetEntry("xl/sharedStrings.xml") is null) return [];
        return Load(archive, "xl/sharedStrings.xml").Descendants(Main + "si")
            .Select(si => string.Concat(si.Descendants(Main + "t").Select(t => t.Value))).ToArray();
    }

    private static XDocument Load(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path) ?? throw new InvalidDataException($"Falta {path} en el Excel.");
        if (entry.Length > MaxXmlBytes) throw new InvalidDataException("El Excel contiene una hoja demasiado grande.");
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXmlBytes });
        return XDocument.Load(reader);
    }

    private static string ResolveSheetPath(string target)
    {
        if (target.Contains('\\') || target.Contains("..", StringComparison.Ordinal) || target.Contains(':'))
            throw new InvalidDataException("La ruta de la hoja es inválida.");
        var path = target.TrimStart('/');
        return path.StartsWith("xl/", StringComparison.Ordinal) ? path : "xl/" + path;
    }

    private static void RequireHeader(Dictionary<string, string> cells, string column, string expected)
    {
        var value = cells.GetValueOrDefault(column, "");
        if (!value.Contains(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"La columna {column} debe ser {expected}.");
    }

    private static decimal Number(string text) => decimal.TryParse(text, NumberStyles.Number,
        CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static DateOnly? ParseDate(string text)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
        {
            try { return DateOnly.FromDateTime(DateTime.FromOADate(serial)); } catch (ArgumentException) { return null; }
        }
        return DateOnly.TryParse(text, CultureInfo.GetCultureInfo("es-PE"), DateTimeStyles.None, out var date) ? date : null;
    }
}
