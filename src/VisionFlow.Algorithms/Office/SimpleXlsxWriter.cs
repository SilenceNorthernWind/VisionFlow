using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace VisionFlow.Algorithms.Office;

/// <summary>
/// 轻量级 .xlsx 写入器（OpenXML 最小实现），不依赖第三方 Excel 组件。
/// 支持追加写入本工具生成的工作簿；读取外部工作簿共享字符串时也做了兼容。
/// </summary>
public static class SimpleXlsxWriter
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>写入工作簿，返回写入后的数据行总数（不含表头）。</summary>
    public static int Write(
        string path,
        string sheetName,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        bool append)
    {
        var mergedHeaders = new List<string>(headers);
        var mergedRows = new List<IReadOnlyList<object?>>();

        if (append && File.Exists(path))
        {
            var existing = TryRead(path);
            if (existing is not null)
            {
                foreach (var header in existing.Value.Headers)
                {
                    if (!mergedHeaders.Contains(header, StringComparer.OrdinalIgnoreCase))
                    {
                        mergedHeaders.Add(header);
                    }
                }

                mergedRows.AddRange(existing.Value.Rows);
            }
        }

        mergedRows.AddRange(rows);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var safeSheetName = SanitizeSheetName(sheetName);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        AddEntry(archive, "[Content_Types].xml", BuildContentTypes());
        AddEntry(archive, "_rels/.rels", BuildRootRelationships());
        AddEntry(archive, "xl/workbook.xml", BuildWorkbook(safeSheetName));
        AddEntry(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRelationships());
        AddEntry(archive, "xl/worksheets/sheet1.xml", BuildSheet(mergedHeaders, mergedRows));

        return mergedRows.Count;
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildContentTypes() => """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
</Types>
""";

    private static string BuildRootRelationships() => """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
</Relationships>
""";

    private static string BuildWorkbook(string sheetName) => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
  <sheets>
    <sheet name="{Escape(sheetName)}" sheetId="1" r:id="rId1"/>
  </sheets>
</workbook>
""";

    private static string BuildWorkbookRelationships() => """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
</Relationships>
""";

    private static string BuildSheet(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var builder = new StringBuilder();
        builder.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n");
        builder.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");

        if (headers.Count > 0)
        {
            builder.Append("<cols>");
            for (var i = 0; i < headers.Count; i++)
            {
                builder.Append($"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"18\" customWidth=\"1\"/>");
            }
            builder.Append("</cols>");
        }

        builder.Append("<sheetData>");

        var rowIndex = 1;
        if (headers.Count > 0)
        {
            AppendRow(builder, rowIndex++, headers.Cast<object?>().ToList());
        }

        foreach (var row in rows)
        {
            AppendRow(builder, rowIndex++, row);
        }

        builder.Append("</sheetData></worksheet>");
        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, int rowIndex, IReadOnlyList<object?> cells)
    {
        builder.Append($"<row r=\"{rowIndex}\">");

        for (var column = 0; column < cells.Count; column++)
        {
            var reference = $"{ColumnName(column)}{rowIndex}";
            var value = cells[column];

            switch (value)
            {
                case null:
                    builder.Append($"<c r=\"{reference}\"/>");
                    break;
                case bool flag:
                    AppendInlineString(builder, reference, flag ? "TRUE" : "FALSE");
                    break;
                case byte or sbyte or short or ushort or int or uint or long or ulong:
                    builder.Append($"<c r=\"{reference}\"><v>{Convert.ToString(value, CultureInfo.InvariantCulture)}</v></c>");
                    break;
                case float or double or decimal:
                    var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (double.IsNaN(number) || double.IsInfinity(number)) number = 0;
                    builder.Append($"<c r=\"{reference}\"><v>{number.ToString("R", CultureInfo.InvariantCulture)}</v></c>");
                    break;
                case DateTime dateTime:
                    AppendInlineString(builder, reference, dateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    break;
                case DateTimeOffset offset:
                    AppendInlineString(builder, reference, offset.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    break;
                default:
                    AppendInlineString(builder, reference, value.ToString() ?? string.Empty);
                    break;
            }
        }

        builder.Append("</row>");
    }

    private static void AppendInlineString(StringBuilder builder, string reference, string text)
    {
        builder.Append($"<c r=\"{reference}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{Escape(text)}</t></is></c>");
    }

    private static (List<string> Headers, List<IReadOnlyList<object?>> Rows)? TryRead(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml");
            if (sheetEntry is null) return null;

            using var sheetStream = sheetEntry.Open();
            var document = XDocument.Load(sheetStream);

            var sharedStrings = new List<string>();
            var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
            if (sharedEntry is not null)
            {
                using var sharedStream = sharedEntry.Open();
                var sharedDocument = XDocument.Load(sharedStream);
                sharedStrings.AddRange(sharedDocument.Descendants(Main + "si").Select(si => string.Concat(si.Descendants(Main + "t").Select(t => t.Value))));
            }

            var matrix = new List<List<string>>();

            foreach (var row in document.Descendants(Main + "row"))
            {
                var cells = new List<string>();
                foreach (var cell in row.Elements(Main + "c"))
                {
                    var reference = cell.Attribute("r")?.Value ?? string.Empty;
                    var index = ColumnIndex(reference);
                    while (cells.Count <= index) cells.Add(string.Empty);

                    var type = cell.Attribute("t")?.Value;
                    var value = cell.Element(Main + "v")?.Value ?? string.Empty;

                    if (type == "inlineStr")
                    {
                        value = string.Concat(cell.Descendants(Main + "t").Select(t => t.Value));
                    }
                    else if (type == "s" && int.TryParse(value, out var sharedIndex) && sharedIndex >= 0 && sharedIndex < sharedStrings.Count)
                    {
                        value = sharedStrings[sharedIndex];
                    }

                    cells[index] = value;
                }

                matrix.Add(cells);
            }

            if (matrix.Count == 0) return null;

            var headers = matrix[0];
            var rows = new List<IReadOnlyList<object?>>();
            foreach (var cells in matrix.Skip(1))
            {
                var values = new List<object?>();
                foreach (var text in cells)
                {
                    values.Add(double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        ? number
                        : text);
                }

                rows.Add(values);
            }

            return (headers, rows);
        }
        catch
        {
            return null;
        }
    }

    private static string ColumnName(int index)
    {
        var name = string.Empty;
        var value = index;
        do
        {
            name = (char)('A' + value % 26) + name;
            value = value / 26 - 1;
        } while (value >= 0);

        return name;
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var c in reference)
        {
            if (c < 'A' || c > 'Z') break;
            index = index * 26 + (c - 'A' + 1);
        }

        return Math.Max(0, index - 1);
    }

    private static string SanitizeSheetName(string name)
    {
        var invalid = new[] { '[', ']', ':', '*', '?', '/', '\\' };
        var cleaned = new string((name ?? string.Empty).Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "Sheet1";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static string Escape(string text)
    {
        var builder = new StringBuilder(text.Length);
        using (var writer = XmlWriter.Create(builder, new XmlWriterSettings { ConformanceLevel = ConformanceLevel.Fragment, OmitXmlDeclaration = true }))
        {
            writer.WriteString(text);
        }

        return builder.ToString();
    }
}
