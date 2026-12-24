using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FinPlan;

internal static class AssistantFileWriter
{
    private const int MaxSheetRows = 1_048_576; // Includes the header.

    internal static long Write(Stream output, string format, IEnumerable<string[]> rows, int[] numberColumns,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var source = rows.GetEnumerator();
        if (!source.MoveNext()) throw new InvalidDataException("Нет заголовка таблицы.");
        return format switch
        {
            "csv" => WriteCsv(output, source, numberColumns, cancellation),
            "xlsx" => WriteXlsx(output, source, numberColumns, cancellation),
            _ => throw new InvalidDataException("Выберите формат CSV или XLSX.")
        };
    }

    private static long WriteCsv(Stream output, IEnumerator<string[]> source, int[] numberColumns,
        CancellationToken cancellation)
    {
        using var writer = new StreamWriter(output, Encoding.UTF8, 16 * 1024, leaveOpen: true);
        long count = 0;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            var row = source.Current;
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0) writer.Write(';');
                var value = count > 0 && numberColumns.Contains(i) ? row[i] : AssistantExport.CsvText(row[i]);
                if (value.AsSpan().IndexOfAny(";\"\r\n") < 0) writer.Write(value);
                else
                {
                    writer.Write('"');
                    writer.Write(value.Replace("\"", "\"\""));
                    writer.Write('"');
                }
            }
            writer.Write("\r\n");
            count++;
        } while (source.MoveNext());
        return count - 1;
    }

    private static long WriteXlsx(Stream output, IEnumerator<string[]> source, int[] numberColumns,
        CancellationToken cancellation)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var header = source.Current;
        var columns = Enumerable.Range(1, header.Length).Select(Column).ToArray();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), NewLineHandling = NewLineHandling.Entitize };
        long count = 0;
        var sheet = 0;
        var more = source.MoveNext();
        do
        {
            cancellation.ThrowIfCancellationRequested();
            using var stream = CreatePart(zip, $"xl/worksheets/sheet{++sheet}.xml");
            using var xml = XmlWriter.Create(stream, settings);
            xml.WriteStartElement("worksheet", "http://schemas.openxmlformats.org/spreadsheetml/2006/main");
            xml.WriteRaw("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");
            xml.WriteStartElement("cols");
            for (var i = 0; i < header.Length; i++)
            {
                var title = header[i];
                var width = title is "Контрагент" or "Статья" ? 45
                    : title.StartsWith("ID ") || title.StartsWith("Номер ") ? 30
                    : Math.Clamp(title.Length + 5, 20, 45);
                xml.WriteRaw($"""<col min="{i + 1}" max="{i + 1}" width="{width}" customWidth="1"/>""");
            }
            xml.WriteEndElement();
            xml.WriteStartElement("sheetData");
            var row = 1;
            WriteRow(xml, row, header, columns, numberColumns);
            while (more && row < MaxSheetRows)
            {
                cancellation.ThrowIfCancellationRequested();
                WriteRow(xml, ++row, source.Current, columns, numberColumns);
                more = source.MoveNext();
            }
            count += row - 1;
            xml.WriteEndElement();
            xml.WriteRaw($"""<autoFilter ref="A1:{columns[^1]}{row}"/>""");
            xml.WriteEndElement();
        } while (more);
        WriteWorkbook(zip, sheet);
        return count;
    }

    private static void WriteRow(XmlWriter xml, int row, string[] values, string[] columns, int[] numberColumns)
    {
        var index = XmlConvert.ToString(row);
        xml.WriteStartElement("row");
        xml.WriteAttributeString("r", index);
        for (var i = 0; i < values.Length; i++)
        {
            xml.WriteStartElement("c");
            xml.WriteStartAttribute("r");
            xml.WriteString(columns[i]);
            xml.WriteString(index);
            xml.WriteEndAttribute();
            if (row > 1 && numberColumns.Contains(i))
            {
                xml.WriteAttributeString("t", "n");
                xml.WriteElementString("v", values[i]);
            }
            else
            {
                if (row == 1) xml.WriteAttributeString("s", "1");
                xml.WriteAttributeString("t", "inlineStr");
                xml.WriteStartElement("is");
                xml.WriteStartElement("t");
                xml.WriteAttributeString("xml", "space", null, "preserve");
                xml.WriteString(values[i]);
                xml.WriteEndElement();
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }

    private static string Column(int number)
    {
        var name = "";
        while (number > 0)
        {
            number--;
            name = (char)('A' + number % 26) + name;
            number /= 26;
        }
        return name;
    }

    private static Stream CreatePart(ZipArchive zip, string path)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
        entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry.Open();
    }

    private static void WriteWorkbook(ZipArchive zip, int sheets)
    {
        foreach (var (path, template) in OpenXmlTemplates.Xlsx)
        {
            using var writer = new StreamWriter(CreatePart(zip, path));
            if (sheets == 1 || path is "_rels/.rels" or "xl/styles.xml")
            {
                writer.Write(template);
                continue;
            }

            var root = XElement.Parse(template);
            var ns = root.Name.Namespace;
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            for (var i = 2; i <= sheets; i++)
            {
                var target = $"worksheets/sheet{i}.xml";
                var id = $"sheet{i}";
                switch (path)
                {
                    case "[Content_Types].xml":
                        root.Add(new XElement(ns + "Override", new XAttribute("PartName", $"/xl/{target}"),
                            new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
                        break;
                    case "xl/workbook.xml":
                        root.Element(ns + "sheets")!.Add(new XElement(ns + "sheet", new XAttribute("name", $"Данные {i}"),
                            new XAttribute("sheetId", i), new XAttribute(rel + "id", id)));
                        break;
                    case "xl/_rels/workbook.xml.rels":
                        root.Add(new XElement(ns + "Relationship", new XAttribute("Id", id),
                            new XAttribute("Type", $"{rel}/worksheet"), new XAttribute("Target", target)));
                        break;
                }
            }
            root.Save(writer, SaveOptions.DisableFormatting);
        }
    }
}
