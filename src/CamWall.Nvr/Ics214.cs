// CamWall NVR - the ICS 214 Activity Log draft, as editable text (.txt), HTML (editable in the browser) and PDF, for
// the RACES officer to review and sign. Built at close-out (and in the evidence package), again when CamWall AI's
// shift summary arrives, and on request (GET /api/deployments/{id}/ics214?format=pdf|txt|html) from the data as it
// stands then. The activity log: deployment start and close, reviewed and escalated events, operator notes, SD-card
// imports, and CamWall AI's hourly summaries; the shift summary goes in its own section. The people boxes (3-5, 6 and
// 8) are left blank for the operator to fill in and sign; the cameras are listed in an attachment after box 8.
//
// The PDF comes from PdfDoc below, a small PDF 1.4 writer (standard Helvetica fonts, no embedded fonts, no
// compression), so no PDF library is needed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace CamWall.Nvr
{
    public partial class NvrServer
    {
        // CamWall AI's summaries for a deployment: shift and hourly ones (and the AI's periodic ones), oldest first
        List<Dictionary<string, object>> SummariesFor(long id)
        {
            return Db.Query("SELECT id, level, start_utc, end_utc, text, event_ids FROM summaries WHERE deployment_id=@p0 ORDER BY start_utc, level", id);
        }

        void Ics214For(long id, string preparer, out string text, out string html, out byte[] pdf)
        {
            var d = Db.Row("SELECT * FROM deployments WHERE id=@p0", id);
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var kit = Db.Query("SELECT * FROM deployment_cameras WHERE deployment_id=@p0", id);
            var events = Db.Query("SELECT * FROM events WHERE deployment_id=@p0 OR (camera_id IN (SELECT camera_id FROM deployment_cameras WHERE deployment_id=@p0) AND COALESCE(end_utc,start_utc)>=@p1 AND start_utc<=@p2) ORDER BY start_utc", id, from, to);
            var notes = Db.Query("SELECT * FROM notes WHERE deployment_id=@p0 ORDER BY utc", id);
            Ics214(d, kit, events, notes, SummariesFor(id), U.Zone(U.S(d, "tz")), out text, out html, out pdf);   // preparer: in the audit log only
        }

        void Ics214Download(WebContext ctx, Session s, long id, string format)
        {
            string text, html; byte[] pdf;
            Ics214For(id, s.User, out text, out html, out pdf);
            var d = Db.Row("SELECT name FROM deployments WHERE id=@p0", id);
            string name = "ICS214-" + U.SafeName(U.S(d, "name")) + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmm'Z'", U.Inv);
            format = (format ?? "html").ToLowerInvariant();
            Db.Audit(s.User, "deployment.ics214", new Dictionary<string, object> { { "deployment", id }, { "format", format } });
            if (format == "pdf") { ctx.Response.SetHeader("Content-Disposition", "attachment; filename=\"" + name + ".pdf\""); S.Bytes2(ctx, 200, "application/pdf", pdf); return; }
            if (format == "txt" || format == "text") { ctx.Response.SetHeader("Content-Disposition", "attachment; filename=\"" + name + ".txt\""); S.Bytes2(ctx, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text)); return; }
            S.Bytes2(ctx, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
        }

        // Writes new ICS 214 exports (after the shift summary arrived): text, HTML and PDF.
        void RewriteIcs214(long id, string by)
        {
            string text, html; byte[] pdf;
            Ics214For(id, by, out text, out html, out pdf);
            var d = Db.Row("SELECT name FROM deployments WHERE id=@p0", id);
            string baseName = Path.Combine(ExportDir, "deployment-" + id + "-" + U.SafeName(U.S(d, "name")) + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", U.Inv) + "-ics214");
            long now = Crypto.NowMs();
            foreach (var x in new[] { new object[] { ".txt", Encoding.UTF8.GetBytes(text), "ics214-text" }, new object[] { ".html", Encoding.UTF8.GetBytes(html), "ics214-html" }, new object[] { ".pdf", pdf, "ics214-pdf" } })
            {
                string f = baseName + (string)x[0];
                File.WriteAllBytes(f, (byte[])x[1]);
                Db.Insert("INSERT INTO exports(deployment_id,kind,path,sha256,created_utc,created_by,bytes) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)", id, (string)x[2], f, U.Sha256File(f), now, by, new FileInfo(f).Length);
            }
        }

        // ICS 214 Activity Log draft: incident, operational period, resources (cameras and positions), and an activity
        // log built from reviewed/escalated events, operator notes, imports and hourly summaries. For the RACES officer
        // to review and sign.
        void Ics214(Dictionary<string, object> d, List<Dictionary<string, object>> kit, List<Dictionary<string, object>> events, List<Dictionary<string, object>> notes,
                    List<Dictionary<string, object>> summaries, TimeZoneInfo z, out string text, out string html, out byte[] pdf)
        {
            long id = U.L(d, "id");
            long from = U.L(d, "started_utc", U.L(d, "start_utc")), to = U.L(d, "closed_utc", U.L(d, "end_utc", Crypto.NowMs()));
            var log = new List<KeyValuePair<long, string>>();
            foreach (var e in events.Where(x => U.S(x, "review_state") == "Reviewed" || U.S(x, "review_state") == "Escalated"))
                log.Add(new KeyValuePair<long, string>(U.L(e, "start_utc"), (U.S(e, "review_state") == "Escalated" ? "ESCALATED: " : "") + (U.S(e, "alert") ?? "event") +
                        " (" + (U.S(e, "severity") ?? "-") + ") on " + CamName(U.S(e, "camera_id")) + ", event " + U.L(e, "id") + (U.S(e, "reviewer") != null ? ", reviewed by " + U.S(e, "reviewer") : "")));
            foreach (var n in notes) log.Add(new KeyValuePair<long, string>(U.L(n, "utc"), "Note (" + U.S(n, "author") + "): " + U.S(n, "text")));
            foreach (var m in summaries.Where(x => U.S(x, "level") == "hour"))
                log.Add(new KeyValuePair<long, string>(U.L(m, "start_utc"), "CamWall AI hourly summary " + U.Local(U.L(m, "start_utc"), z, "HH:mm") + "-" + U.Local(U.L(m, "end_utc"), z, "HH:mm") + " (check before signing): " + U.S(m, "text")));
            if (id > 0)
                foreach (var im in Db.Query("SELECT * FROM imports WHERE deployment_id=@p0 AND state IN ('done','done with errors') ORDER BY id", id))
                    log.Add(new KeyValuePair<long, string>(U.L(im, "finished_utc", U.L(im, "created_utc")), "SD card imported for " + CamName(U.S(im, "camera_id")) + ": " + U.L(im, "files_done") + " file(s), " +
                            U.L(im, "segments") + " piece(s)" + (U.L(im, "unverified") > 0 ? ", " + U.L(im, "unverified") + " with time unverified" : "") + " (by " + U.S(im, "created_by") + ")"));
            string ts = U.S(d, "time_source");
            log.Add(new KeyValuePair<long, string>(from, "Deployment started; " + kit.Count + " camera(s) recording" + (ts != null ? "; NVR time source: " + ts : "") + LlmLogText(d)));
            log.Add(new KeyValuePair<long, string>(to, "Deployment closed"));
            log = log.OrderBy(x => x.Key).ToList();
            string tzName = z.Id;
            string period = U.Local(from, z, "yyyy-MM-dd HH:mm") + " to " + U.Local(to, z, "yyyy-MM-dd HH:mm") + " (" + tzName + ")";
            var shift = summaries.Where(x => U.S(x, "level") == "shift").OrderByDescending(x => U.L(x, "id")).FirstOrDefault();
            string generated = U.Local(Crypto.NowMs(), z, "yyyy-MM-dd HH:mm");
            const int BlankRows = 6;   // box 6 rows for the operator to fill in

            var t = new StringBuilder();
            t.Append("ACTIVITY LOG (ICS 214) - DRAFT generated by CamWall NVR ").Append(generated).Append(", review, complete and sign before use\n\n");
            t.Append("1. Incident Name: ").Append(U.S(d, "name")).Append('\n');
            t.Append("2. Operational Period: ").Append(period).Append('\n');
            t.Append("3. Name: ____________________    4. ICS Position: ____________________    5. Home Agency (and Unit): ____________________\n");
            t.Append("   Location: ").Append(U.S(d, "location") ?? "").Append("    Net control: ").Append(U.S(d, "net_control") ?? "").Append('\n');
            t.Append("6. Resources Assigned (Name | ICS Position | Home Agency and Unit):\n");
            for (int i = 0; i < BlankRows; i++) t.Append("   ____________________ | ____________________ | ____________________\n");
            t.Append("7. Activity Log:\n");
            foreach (var l in log) t.Append("   ").Append(U.Local(l.Key, z, "MM/dd HH:mm")).Append("  ").Append(l.Value).Append('\n');
            if (shift != null) t.Append("\nShift summary (CamWall AI, check before signing):\n").Append(U.S(shift, "text")).Append('\n');
            t.Append("\n8. Prepared by: Name ____________________  Position/Title ____________________  Signature ______________  Date/Time ______________\n");
            t.Append("\nAttachment: cameras (CamWall NVR)\n");
            foreach (var k in kit) t.Append("   - ").Append(CamName(U.S(k, "camera_id"))).Append(" | position: ").Append(U.S(k, "position") ?? "-").Append(" | record: ").Append(RecordText(k)).Append('\n');
            text = t.ToString();

            Func<string, string> H = WebUtility.HtmlEncode;
            var h = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>ICS 214 - " + H(U.S(d, "name")) + "</title><style>" +
                "body{font:13px Arial,sans-serif;margin:24px}table{border-collapse:collapse;width:100%;margin:6px 0}td,th{border:1px solid #333;padding:4px 6px;text-align:left;vertical-align:top}" +
                "h1{font-size:18px}.draft{color:#a00}@media print{.draft{display:none}}</style></head><body>");
            h.Append("<h1>ACTIVITY LOG (ICS 214)</h1><p class=\"draft\">Draft generated by CamWall NVR " + H(generated) + ". Review, complete and sign before use. Print to PDF from the browser.</p>");
            h.Append("<table><tr><th>1. Incident Name</th><td>" + H(U.S(d, "name")) + "</td><th>2. Operational Period</th><td>" + H(period) + "</td></tr>");
            h.Append("<tr><th>3. Name</th><td contenteditable></td><th>4. ICS Position</th><td contenteditable></td></tr>");
            h.Append("<tr><th>5. Home Agency (and Unit)</th><td contenteditable></td><th>Location / Net control</th><td contenteditable>" + H((U.S(d, "location") ?? "") + " / " + (U.S(d, "net_control") ?? "")) + "</td></tr></table>");
            h.Append("<h3>6. Resources Assigned</h3><table><tr><th>Name</th><th>ICS Position</th><th>Home Agency (and Unit)</th></tr>");
            for (int i = 0; i < BlankRows; i++) h.Append("<tr style=\"height:22px\"><td contenteditable></td><td contenteditable></td><td contenteditable></td></tr>");
            h.Append("</table><h3>7. Activity Log</h3><table><tr><th style=\"width:110px\">Date/Time</th><th>Notable Activities</th></tr>");
            foreach (var l in log) h.Append("<tr><td>" + H(U.Local(l.Key, z, "MM/dd HH:mm")) + "</td><td contenteditable>" + H(l.Value) + "</td></tr>");
            h.Append("</table>");
            if (shift != null) h.Append("<h3>Shift summary <span class=\"draft\">(CamWall AI, check before signing)</span></h3><p contenteditable style=\"white-space:pre-wrap\">" + H(U.S(shift, "text")) + "</p>");
            h.Append("<table><tr><th>8. Prepared by: Name</th><td contenteditable></td><th>Position/Title</th><td contenteditable></td></tr>" +
                     "<tr><th>Signature</th><td style=\"height:28px\"></td><th>Date/Time</th><td contenteditable></td></tr></table>");
            h.Append("<p>ICS 214, Page 1</p>");
            h.Append("<h3>Attachment: cameras (CamWall NVR)</h3><table><tr><th>Camera</th><th>Position</th><th>Recording</th></tr>");
            foreach (var k in kit) h.Append("<tr><td>" + H(CamName(U.S(k, "camera_id"))) + "</td><td>" + H(U.S(k, "position") ?? "") + "</td><td>" + H(RecordText(k)) + "</td></tr>");
            h.Append("</table></body></html>");
            html = h.ToString();

            // the PDF, laid out like the form
            var p = new PdfDoc { Footer = "ICS 214 draft generated by CamWall NVR " + generated + " - review, complete and sign before use" };
            p.Heading("ACTIVITY LOG (ICS 214)", 15);
            p.Table(new[] { 0.5, 0.5 }, new[] { "1. Incident Name: " + U.S(d, "name"), "2. Operational Period: " + period });
            p.Table(new[] { 0.34, 0.33, 0.33 }, new[] { "3. Name:", "4. ICS Position:", "5. Home Agency (and Unit):" });
            p.Table(new[] { 0.5, 0.5 }, new[] { "Location: " + (U.S(d, "location") ?? ""), "Net control: " + (U.S(d, "net_control") ?? "") });
            p.Gap(6); p.Heading("6. Resources Assigned", 11);
            p.Table(new[] { 0.34, 0.33, 0.33 }, new[] { "Name", "ICS Position", "Home Agency (and Unit)" }, true);
            for (int i = 0; i < BlankRows; i++) p.Table(new[] { 0.34, 0.33, 0.33 }, new[] { " ", " ", " " });
            p.Gap(6); p.Heading("7. Activity Log", 11);
            p.Table(new[] { 0.16, 0.84 }, new[] { "Date/Time", "Notable Activities" }, true);
            foreach (var l in log) p.Table(new[] { 0.16, 0.84 }, new[] { U.Local(l.Key, z, "MM/dd HH:mm"), l.Value });
            if (shift != null) { p.Gap(6); p.Heading("Shift summary (CamWall AI, check before signing)", 11); p.Para(U.S(shift, "text"), 9); }
            p.Gap(10);
            p.Table(new[] { 0.5, 0.5 }, new[] { "8. Prepared by: Name:", "Position/Title:" });
            p.Table(new[] { 0.5, 0.5 }, new[] { "Signature:", "Date/Time:" });
            p.Gap(10); p.Heading("Attachment: cameras (CamWall NVR)", 11);
            p.Table(new[] { 0.4, 0.3, 0.3 }, new[] { "Camera", "Position", "Recording" }, true);
            foreach (var k in kit) p.Table(new[] { 0.4, 0.3, 0.3 }, new[] { CamName(U.S(k, "camera_id")), U.S(k, "position") ?? "", RecordText(k) });
            pdf = p.Save();
        }
    }

    // A small PDF writer: US Letter pages, Helvetica and Helvetica-Bold (WinAnsi), wrapped paragraphs and table rows
    // with borders, page breaks and a footer with page numbers.
    public class PdfDoc
    {
        const double W = 612, H = 792, M = 40;
        readonly List<StringBuilder> pages = new List<StringBuilder>();
        StringBuilder cur;
        double y;
        public string Footer = "";

        // Helvetica glyph widths (1/1000 em) for ASCII 32..126, from the AFM; bold is taken as about 6% wider
        static readonly int[] Wd = {
            278,278,355,556,556,889,667,191,333,333,389,584,278,333,278,278,556,556,556,556,556,556,556,556,556,556,278,278,584,584,584,556,
            1015,667,667,722,722,667,611,778,722,278,500,667,556,833,722,778,667,778,722,667,611,722,667,944,667,667,611,278,278,278,469,556,
            333,556,556,500,556,556,278,556,556,222,222,500,222,833,556,556,556,556,333,500,278,556,500,722,500,500,500,334,260,334,584 };

        public static double TextWidth(string s, double size, bool bold)
        {
            double w = 0;
            foreach (char c in s ?? "") w += c >= 32 && c <= 126 ? Wd[c - 32] : 556;
            return w * size / 1000.0 * (bold ? 1.06 : 1.0);
        }

        public PdfDoc() { NewPage(); }

        void NewPage() { cur = new StringBuilder(); pages.Add(cur); y = H - M; }
        void Need(double h) { if (y - h < M + 20) NewPage(); }

        static string Esc(string s)
        {
            var b = new StringBuilder();
            foreach (char c in s ?? "")
            {
                char ch = c;
                if (ch == '‘' || ch == '’') ch = '\''; else if (ch == '“' || ch == '”') ch = '"'; else if (ch == '–' || ch == '—') ch = '-';
                else if (ch == '…') { b.Append("..."); continue; }
                if (ch == '(' || ch == ')' || ch == '\\') b.Append('\\').Append(ch);
                else if (ch < 32) b.Append(' ');
                else if (ch > 255) b.Append('?');
                else b.Append(ch);
            }
            return b.ToString();
        }
        static string N(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); }

        void Text(StringBuilder pg, double x, double yy, double size, bool bold, string s)
        {
            pg.Append("BT /").Append(bold ? "F2 " : "F1 ").Append(N(size)).Append(" Tf ").Append(N(x)).Append(' ').Append(N(yy)).Append(" Td (").Append(Esc(s)).Append(") Tj ET\n");
        }

        // wrap text into lines no wider than width
        public static List<string> Wrap(string text, double size, bool bold, double width)
        {
            var lines = new List<string>();
            foreach (var para in (text ?? "").Replace("\r", "").Split('\n'))
            {
                string line = "";
                foreach (var word in para.Split(' '))
                {
                    string w = word;
                    string test = line.Length == 0 ? w : line + " " + w;
                    if (TextWidth(test, size, bold) <= width) { line = test; continue; }
                    if (line.Length > 0) lines.Add(line);
                    // a single word wider than the line: break it
                    while (TextWidth(w, size, bold) > width && w.Length > 1)
                    {
                        int n = w.Length - 1;
                        while (n > 1 && TextWidth(w.Substring(0, n), size, bold) > width) n--;
                        lines.Add(w.Substring(0, n)); w = w.Substring(n);
                    }
                    line = w;
                }
                lines.Add(line);
            }
            return lines;
        }

        public void Heading(string s, double size) { Need(size + 8); y -= size + 2; Text(cur, M, y, size, true, s); y -= 6; }
        public void Gap(double h) { y -= h; }

        public void Para(string s, double size)
        {
            foreach (var l in Wrap(s, size, false, W - 2 * M)) { Need(size + 3); y -= size + 2; Text(cur, M, y, size, false, l); }
            y -= 2;
        }

        // One table row: columns as fractions of the width, text wrapped in each cell, a border round every cell.
        public void Table(double[] cols, string[] cells, bool header = false)
        {
            const double size = 9, pad = 3, lh = 11;
            double tw = W - 2 * M;
            var wrapped = new List<List<string>>();
            int rows = 1;
            for (int i = 0; i < cols.Length; i++) { var l = Wrap(i < cells.Length ? cells[i] : "", size, header, cols[i] * tw - 2 * pad); wrapped.Add(l); rows = Math.Max(rows, l.Count); }
            int start = 0;
            while (start < rows)
            {
                // as many lines as fit on this page (a long cell continues on the next page)
                int fit = Math.Max(1, (int)Math.Floor((y - M - 20 - 2 * pad) / lh));
                if (fit < 2 && rows - start > 1) { NewPage(); continue; }
                int n = Math.Min(rows - start, fit);
                double h = n * lh + 2 * pad, x = M;
                if (header) cur.Append("0.9 g ").Append(N(M)).Append(' ').Append(N(y - h)).Append(' ').Append(N(tw)).Append(' ').Append(N(h)).Append(" re f 0 g\n");
                for (int i = 0; i < cols.Length; i++)
                {
                    double cw = cols[i] * tw;
                    cur.Append("0.5 w ").Append(N(x)).Append(' ').Append(N(y - h)).Append(' ').Append(N(cw)).Append(' ').Append(N(h)).Append(" re S\n");
                    for (int k = 0; k < n && start + k < wrapped[i].Count; k++) Text(cur, x + pad, y - pad - (k + 1) * lh + 2.5, size, header, wrapped[i][start + k]);
                    x += cw;
                }
                y -= h;
                start += n;
                if (start < rows) NewPage();
            }
        }

        public byte[] Save()
        {
            var objs = new List<string>();   // object bodies, numbered from 1
            // 1 catalog, 2 pages, 3 F1, 4 F2, then a page and its content per page
            objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
            var kids = new StringBuilder();
            for (int i = 0; i < pages.Count; i++) kids.Append(5 + i * 2).Append(" 0 R ");
            objs.Add("<< /Type /Pages /Kids [ " + kids + "] /Count " + pages.Count + " >>");
            objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
            objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
            for (int i = 0; i < pages.Count; i++)
            {
                var c = new StringBuilder(pages[i].ToString());
                Text(c, M, 24, 8, false, Footer);
                string pn = "Page " + (i + 1) + " of " + pages.Count;
                Text(c, W - M - TextWidth(pn, 8, false), 24, 8, false, pn);
                objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + N(W) + " " + N(H) + "] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents " + (6 + i * 2) + " 0 R >>");
                string body = c.ToString();
                objs.Add("<< /Length " + Latin1.GetByteCount(body) + " >>\nstream\n" + body + "endstream");
            }
            var ms = new MemoryStream();
            Action<string> w = x => { var b = Latin1.GetBytes(x); ms.Write(b, 0, b.Length); };
            w("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
            var offs = new List<long>();
            for (int i = 0; i < objs.Count; i++) { offs.Add(ms.Position); w((i + 1) + " 0 obj\n" + objs[i] + "\nendobj\n"); }
            long xref = ms.Position;
            var x2 = new StringBuilder("xref\n0 " + (objs.Count + 1) + "\n0000000000 65535 f \n");
            foreach (var o in offs) x2.Append(o.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
            x2.Append("trailer\n<< /Size " + (objs.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
            w(x2.ToString());
            return ms.ToArray();
        }

        static readonly Encoding Latin1 = Encoding.Latin1;
    }
}
