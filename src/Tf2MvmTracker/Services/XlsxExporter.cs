using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

/// <summary>
/// Zero-dependency native Excel (.xlsx) exporter using OpenXML via System.IO.Compression.
/// Produces a styled sheet with dark Mann Co. header, frozen header rows, AutoFilter,
/// text-formatted 17-digit SteamID64 (never turns into scientific notation), and clickable Steam hyperlinks.
/// </summary>
public static class XlsxExporter
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string HyperlinkRelType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";

    public static void Write(string path, IEnumerable<TeammateRecord> players, DateOnly? day = null)
    {
        var list = players.ToList();
        var exportedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var totalMaps = list.Sum(player => player.MatchCount);

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false);

        WriteEntry(zip, "[Content_Types].xml", BuildContentTypes());
        WriteEntry(zip, "_rels/.rels", BuildRootRels());
        WriteEntry(zip, "xl/workbook.xml", BuildWorkbook());
        WriteEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels());
        WriteEntry(zip, "xl/styles.xml", BuildStyles());
        WriteEntry(zip, "xl/worksheets/sheet1.xml", xw => WriteWorksheet(xw, list, exportedAt, totalMaps, day));
        WriteEntry(zip, "xl/worksheets/_rels/sheet1.xml.rels", xw => WriteWorksheetRels(xw, list));
    }

    private static void WriteEntry(ZipArchive zip, string entryName, string xml)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(xml);
    }

    private static void WriteEntry(ZipArchive zip, string entryName, Action<XmlWriter> writeXml)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var xw = XmlWriter.Create(stream, new XmlWriterSettings
        {
            OmitXmlDeclaration = false,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false
        });
        writeXml(xw);
        xw.Flush();
    }

    private static string BuildContentTypes() => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="{ContentTypesNs}">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
</Types>
""";

    private static string BuildRootRels() => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="{PkgRelNs}">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
</Relationships>
""";

    private static string BuildWorkbook() => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="{MainNs}" xmlns:r="{RelNs}">
  <sheets>
    <sheet name="TF2 MvM 队友名录" sheetId="1" r:id="rId1"/>
  </sheets>
</workbook>
""";

    private static string BuildWorkbookRels() => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="{PkgRelNs}">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
</Relationships>
""";

    private static string BuildStyles() => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="{MainNs}">
  <fonts count="7">
    <font><sz val="11"/><color rgb="FF1E1913"/><name val="Microsoft YaHei UI"/></font>
    <font><b/><sz val="14"/><color rgb="FFF2A33A"/><name val="Microsoft YaHei UI"/></font>
    <font><sz val="10"/><color rgb="FFD6CBBB"/><name val="Microsoft YaHei UI"/></font>
    <font><b/><sz val="11"/><color rgb="FFF3ECE0"/><name val="Microsoft YaHei UI"/></font>
    <font><sz val="10.5"/><color rgb="FF274F78"/><name val="Consolas"/></font>
    <font><b/><sz val="11"/><color rgb="FF9A5B0A"/><name val="Microsoft YaHei UI"/></font>
    <font><u/><sz val="10.5"/><color rgb="FF1F5AA6"/><name val="Consolas"/></font>
  </fonts>
  <fills count="6">
    <fill><patternFill patternType="none"/></fill>
    <fill><patternFill patternType="gray125"/></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FF221E19"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FF2B2620"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FF1C1915"/><bgColor indexed="64"/></patternFill></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FFFAF6EE"/><bgColor indexed="64"/></patternFill></fill>
  </fills>
  <borders count="3">
    <border><left/><right/><top/><bottom/><diagonal/></border>
    <border><left/><right/><top/><bottom style="medium"><color rgb="FFF2A33A"/></bottom><diagonal/></border>
    <border><left/><right/><top/><bottom style="thin"><color rgb="FFE5DDD0"/></bottom><diagonal/></border>
  </borders>
  <cellStyleXfs count="1">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0"/>
  </cellStyleXfs>
  <cellXfs count="12">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
    <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment horizontal="left" vertical="center" indent="1"/></xf>
    <xf numFmtId="0" fontId="2" fillId="3" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment horizontal="left" vertical="center" indent="1"/></xf>
    <xf numFmtId="0" fontId="3" fillId="4" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="0" fontId="0" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="0" fontId="0" fillId="5" borderId="2" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="49" fontId="4" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="49" fontId="4" fillId="5" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="1" fontId="5" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center"/></xf>
    <xf numFmtId="1" fontId="5" fillId="5" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center"/></xf>
    <xf numFmtId="0" fontId="6" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
    <xf numFmtId="0" fontId="6" fillId="5" borderId="2" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="left" vertical="center"/></xf>
  </cellXfs>
</styleSheet>
""";

    private static void WriteWorksheet(XmlWriter xw, IReadOnlyList<TeammateRecord> players, string exportedAt,
        int totalMaps, DateOnly? day)
    {
        xw.WriteStartDocument(standalone: true);
        xw.WriteStartElement("worksheet", MainNs);
        xw.WriteAttributeString("xmlns", "r", null, RelNs);

        // Freeze top 3 rows (banner + summary + headers)
        xw.WriteStartElement("sheetViews");
        xw.WriteStartElement("sheetView");
        xw.WriteAttributeString("workbookViewId", "0");
        xw.WriteStartElement("pane");
        xw.WriteAttributeString("ySplit", "3");
        xw.WriteAttributeString("topLeftCell", "A4");
        xw.WriteAttributeString("activePane", "bottomLeft");
        xw.WriteAttributeString("state", "frozen");
        xw.WriteEndElement();
        xw.WriteEndElement();
        xw.WriteEndElement();

        // Generous column widths so values never clip into ###
        double[] widths = [28, 22, 12, day.HasValue ? 42 : 24, 21, 21, 50, 8];
        xw.WriteStartElement("cols");
        for (var i = 0; i < widths.Length; i++)
        {
            xw.WriteStartElement("col");
            xw.WriteAttributeString("min", (i + 1).ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("max", (i + 1).ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("width", widths[i].ToString(CultureInfo.InvariantCulture));
            xw.WriteAttributeString("customWidth", "1");
            xw.WriteEndElement();
        }

        xw.WriteEndElement();

        xw.WriteStartElement("sheetData");

        // Row 1: Title Banner
        WriteRowStart(xw, 1, 30);
        var title = day is { } date ? $"TF2 MvM 队友名录  ·  {date:yyyy-MM-dd}" : "TF2 MvM 队友名录  ·  MANN CO.";
        WriteStringCell(xw, "A1", title, style: 1);
        for (var c = 1; c < widths.Length; c++)
            WriteEmptyStyledCell(xw, $"{(char)('A' + c)}1", style: 1);
        xw.WriteEndElement();

        // Row 2: Summary Bar
        WriteRowStart(xw, 2, 22);
        WriteStringCell(xw, "A2", $"导出时间：{exportedAt}    |    共 {players.Count} 位队友    |    累计 {totalMaps} 地图人次", style: 2);
        for (var c = 1; c < widths.Length; c++)
            WriteEmptyStyledCell(xw, $"{(char)('A' + c)}2", style: 2);
        xw.WriteEndElement();

        // Row 3: Column Headers
        string[] headers = day.HasValue
            ? ["昵称", "SteamID64", "当天地图数", "当天地图与任务", "当天最近", "当天起始", "Steam 主页", "好友"]
            : ["昵称", "SteamID64", "地图数", "最近地图", "最近遇到", "首次遇到", "Steam 主页", "好友"];
        WriteRowStart(xw, 3, 25);
        for (var c = 0; c < headers.Length; c++)
            WriteStringCell(xw, $"{(char)('A' + c)}3", headers[c], style: 3);
        xw.WriteEndElement();

        // Data Rows (starting at row 4)
        for (var i = 0; i < players.Count; i++)
        {
            var player = players[i];
            var rowNum = i + 4;
            var alt = i % 2 == 1 ? 1 : 0;
            WriteRowStart(xw, rowNum, 22);
            WriteStringCell(xw, $"A{rowNum}", SafeText(player.Nickname), style: 4 + alt);
            WriteStringCell(xw, $"B{rowNum}", player.SteamId64.ToString(CultureInfo.InvariantCulture), style: 6 + alt);
            WriteNumberCell(xw, $"C{rowNum}", player.MatchCount, style: 8 + alt);
            WriteStringCell(xw, $"D{rowNum}", SafeText(player.MapSummary), style: 4 + alt);
            WriteStringCell(xw, $"E{rowNum}", player.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), style: 6 + alt);
            WriteStringCell(xw, $"F{rowNum}", player.FirstSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), style: 6 + alt);
            WriteStringCell(xw, $"G{rowNum}", player.ProfileUrl, style: 10 + alt);
            WriteStringCell(xw, $"H{rowNum}", player.IsFriend ? "是" : "否", style: 4 + alt);
            xw.WriteEndElement();
        }

        xw.WriteEndElement(); // sheetData

        // AutoFilter on header + data rows
        var lastRow = Math.Max(3, players.Count + 3);
        xw.WriteStartElement("autoFilter");
        xw.WriteAttributeString("ref", $"A3:H{lastRow}");
        xw.WriteEndElement();

        // Merge banner & summary rows
        xw.WriteStartElement("mergeCells");
        xw.WriteAttributeString("count", "2");
        xw.WriteStartElement("mergeCell");
        xw.WriteAttributeString("ref", "A1:H1");
        xw.WriteEndElement();
        xw.WriteStartElement("mergeCell");
        xw.WriteAttributeString("ref", "A2:H2");
        xw.WriteEndElement();
        xw.WriteEndElement();

        // Clickable Steam profile hyperlinks
        if (players.Count > 0)
        {
            xw.WriteStartElement("hyperlinks");
            for (var i = 0; i < players.Count; i++)
            {
                var rowNum = i + 4;
                xw.WriteStartElement("hyperlink");
                xw.WriteAttributeString("ref", $"G{rowNum}");
                xw.WriteAttributeString("id", RelNs, $"rId{i + 1}");
                xw.WriteEndElement();
            }

            xw.WriteEndElement();
        }

        xw.WriteEndElement(); // worksheet
        xw.WriteEndDocument();
    }

    private static void WriteWorksheetRels(XmlWriter xw, IReadOnlyList<TeammateRecord> players)
    {
        xw.WriteStartDocument(standalone: true);
        xw.WriteStartElement("Relationships", PkgRelNs);
        for (var i = 0; i < players.Count; i++)
        {
            xw.WriteStartElement("Relationship");
            xw.WriteAttributeString("Id", $"rId{i + 1}");
            xw.WriteAttributeString("Type", HyperlinkRelType);
            xw.WriteAttributeString("Target", players[i].ProfileUrl);
            xw.WriteAttributeString("TargetMode", "External");
            xw.WriteEndElement();
        }

        xw.WriteEndElement();
        xw.WriteEndDocument();
    }

    private static void WriteRowStart(XmlWriter xw, int rowIndex, double height)
    {
        xw.WriteStartElement("row");
        xw.WriteAttributeString("r", rowIndex.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("ht", height.ToString(CultureInfo.InvariantCulture));
        xw.WriteAttributeString("customHeight", "1");
    }

    private static void WriteEmptyStyledCell(XmlWriter xw, string cellRef, int style)
    {
        xw.WriteStartElement("c");
        xw.WriteAttributeString("r", cellRef);
        xw.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();
    }

    private static void WriteStringCell(XmlWriter xw, string cellRef, string value, int style)
    {
        xw.WriteStartElement("c");
        xw.WriteAttributeString("r", cellRef);
        xw.WriteAttributeString("t", "inlineStr");
        xw.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
        xw.WriteStartElement("is");
        xw.WriteStartElement("t");
        if (value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])))
            xw.WriteAttributeString("xml", "space", null, "preserve");
        xw.WriteString(SanitizeXml(value));
        xw.WriteEndElement();
        xw.WriteEndElement();
        xw.WriteEndElement();
    }

    private static void WriteNumberCell(XmlWriter xw, string cellRef, int value, int style)
    {
        xw.WriteStartElement("c");
        xw.WriteAttributeString("r", cellRef);
        xw.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
        xw.WriteElementString("v", value.ToString(CultureInfo.InvariantCulture));
        xw.WriteEndElement();
    }

    private static string SafeText(string value)
    {
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' ||
            value.FirstOrDefault() is '\t' or '\r' or '\n')
            return "'" + value;
        return value;
    }

    private static string SanitizeXml(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (XmlConvert.IsXmlChar(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }
}
