using System.IO.Compression;
using System.Text;

namespace NetDeck.Reporting;

/// <summary>工作表中的单元格；Numeric 为 true 时按数字写入（耗时等）。</summary>
public readonly record struct XlsxCell(string Text, bool Numeric = false)
{
    public static implicit operator XlsxCell(string text) => new(text);
}

/// <summary>一张工作表：表头、数据行与列宽。首行冻结并带筛选按钮。</summary>
public sealed record XlsxSheet(
    string Name,
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<XlsxCell>> Rows,
    IReadOnlyList<double>? ColumnWidths = null);

/// <summary>
/// 最小 OOXML 写入：生成单工作表的 .xlsx，不依赖第三方库。
/// 文本用 inlineStr（不需要共享字符串表），表头加粗并带浅色底纹，
/// 内容按列宽换行，首行冻结并附带筛选。Excel / WPS 均可直接打开。
/// </summary>
public static class XlsxWriter
{
    public static void Write(string path, XlsxSheet sheet)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, Build(sheet));
    }

    public static byte[] Build(XlsxSheet sheet)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml", ContentTypes);
            Add(zip, "_rels/.rels", RootRels);
            Add(zip, "xl/workbook.xml", Workbook(sheet.Name));
            Add(zip, "xl/_rels/workbook.xml.rels", WorkbookRels);
            Add(zip, "xl/styles.xml", Styles);
            Add(zip, "xl/worksheets/sheet1.xml", Worksheet(sheet));
        }
        return buffer.ToArray();
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string Worksheet(XlsxSheet sheet)
    {
        var sb = new StringBuilder(16 * 1024);
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""")
          .Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""")
          .Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");

        if (sheet.ColumnWidths is { Count: > 0 } widths)
        {
            sb.Append("<cols>");
            for (var i = 0; i < widths.Count; i++)
                sb.Append("<col min='").Append(i + 1).Append("' max='").Append(i + 1)
                  .Append("' width='").Append(widths[i].ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
                  .Append("' customWidth='1'/>");
            sb.Append("</cols>");
        }

        sb.Append("<sheetData>");
        AppendRow(sb, 1, sheet.Headers.Select(h => new XlsxCell(h)), header: true);
        for (var r = 0; r < sheet.Rows.Count; r++)
            AppendRow(sb, r + 2, sheet.Rows[r], header: false);
        sb.Append("</sheetData>");

        if (sheet.Headers.Count > 0)
            sb.Append("<autoFilter ref=\"A1:").Append(ColumnName(sheet.Headers.Count - 1))
              .Append(sheet.Rows.Count + 1).Append("\"/>");

        sb.Append("<pageMargins left='0.7' right='0.7' top='0.75' bottom='0.75' header='0.3' footer='0.3'/>")
          .Append("</worksheet>");
        return sb.ToString();
    }

    private static void AppendRow(StringBuilder sb, int row, IEnumerable<XlsxCell> cells, bool header)
    {
        sb.Append("<row r='").Append(row).Append("'>");
        var column = 0;
        foreach (var cell in cells)
        {
            var reference = ColumnName(column++) + row;
            if (cell.Numeric && TryNumber(cell.Text, out var number))
            {
                sb.Append("<c r='").Append(reference).Append("' t='n'><v>").Append(number).Append("</v></c>");
                continue;
            }

            sb.Append("<c r='").Append(reference).Append("' t='inlineStr' s='").Append(header ? 1 : 2).Append("'><is><t xml:space='preserve'>")
              .Append(Escape(Neutralize(cell.Text)))
              .Append("</t></is></c>");
        }
        sb.Append("</row>");
    }

    /// <summary>以 = + - @ 开头的文本会被 Excel 当作公式，前置单引号按文本显示。</summary>
    private static string Neutralize(string text) =>
        text.Length > 0 && text[0] is '=' or '+' or '-' or '@' ? "'" + text : text;

    private static bool TryNumber(string text, out string value)
    {
        value = "";
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number)) return false;
        value = number.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>列号转字母：0 → A，26 → AA。</summary>
    public static string ColumnName(int index)
    {
        var name = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26)
            name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    private static string Escape(string text) => text
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&apos;")
        // XML 1.0 不允许的控制字符会让 Excel 拒绝打开文件
        .Replace("\u0000", "").Replace("\u0001", "").Replace("\u0002", "").Replace("\u0003", "")
        .Replace("\u0004", "").Replace("\u0005", "").Replace("\u0006", "").Replace("\u0007", "")
        .Replace("\u000B", "").Replace("\u000C", "").Replace("\u000E", "").Replace("\u000F", "");

    private static string Workbook(string name)
    {
        var sheetName = string.IsNullOrWhiteSpace(name) ? "Sheet1" : name;
        foreach (var c in new[] { ':', '\\', '/', '?', '*', '[', ']' })
            sheetName = sheetName.Replace(c, '_');
        if (sheetName.Length > 31) sheetName = sheetName[..31];
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
               "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
               "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
               "<sheets><sheet name=\"" + Escape(sheetName) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>";
    }

    private const string ContentTypes =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""" +
        """<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""" +
        """<Default Extension="xml" ContentType="application/xml"/>""" +
        """<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""" +
        """<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""" +
        """<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""" +
        "</Types>";

    private const string RootRels =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" +
        """<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>""" +
        "</Relationships>";

    private const string WorkbookRels =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" +
        """<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>""" +
        """<Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""" +
        "</Relationships>";

    private const string Styles =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""" +
        """<fonts count="2"><font><sz val="11"/><name val="Calibri"/></font>""" +
        """<font><b/><sz val="11"/><name val="Calibri"/></font></fonts>""" +
        """<fills count="3"><fill><patternFill patternType="none"/></fill>""" +
        """<fill><patternFill patternType="gray125"/></fill>""" +
        """<fill><patternFill patternType="solid"><fgColor rgb="FFF3F4F6"/><bgColor indexed="64"/></patternFill></fill></fills>""" +
        """<borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>""" +
        """<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>""" +
        """<cellXfs count="3">""" +
        """<xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>""" +
        """<xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center"/></xf>""" +
        """<xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf>""" +
        """</cellXfs>""" +
        """<cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>""" +
        "</styleSheet>";
}
