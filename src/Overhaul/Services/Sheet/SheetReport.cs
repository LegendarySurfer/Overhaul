using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Overhaul.Services.Health;
using Info = Overhaul.Services.MachineInfo;

namespace Overhaul.Services.Sheet;

/// <summary>
/// Guarda la ficha, junto con el último chequeo del estado, como una página web autónoma (sin archivos ni
/// conexiones externas) que se abre en cualquier navegador y se puede imprimir o guardar como PDF. Se guarda solo la
/// última (Ficha del equipo.html en la carpeta del equipo): cada una sustituye a la anterior, que ya no vale.
/// </summary>
internal static class SheetReport
{
    /// <summary>Carpeta de este equipo en el USB: datos\equipos\&lt;ID del equipo&gt;.</summary>
    public static string Folder(string machineId) => AppPaths.Machine(machineId);

    private const string FileName = "Ficha del equipo.html";

    public static string Save(MachineSheet sheet, HealthReport? health)
    {
        var now = DateTime.Now;
        var folder = AppPaths.Ensure(Folder(sheet.MachineId));
        var path = Path.Combine(folder, FileName);
        var partial = path + ".part";
        File.WriteAllText(partial, Render(sheet, health, now), new UTF8Encoding(false));
        File.Move(partial, path, overwrite: true);

        DeleteOldReports(folder);
        return path;
    }

    /// <summary>
    /// Las fichas de antes llevaban la fecha en el nombre y se iban acumulando: la más reciente pasa a ser la ficha (si no
    /// hay una nueva) y las demás se borran.
    /// </summary>
    public static void MigrateOldReports(string folder)
    {
        if (!Directory.Exists(folder)) return;
        var path = Path.Combine(folder, FileName);
        // El nombre lleva la fecha (Ficha del equipo 2026-12-03 10-08.html): ordenarlo por nombre es ordenarlo por fecha.
        var newest = Directory.EnumerateFiles(folder, "Ficha del equipo *.html").Max(StringComparer.Ordinal);
        if (newest is null) return;
        try
        {
            if (!File.Exists(path)) File.Move(newest, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido renombrar la ficha {newest}: {ex.Message}");
            return;
        }
        DeleteOldReports(folder);
    }

    private static void DeleteOldReports(string folder)
    {
        foreach (var old in Directory.EnumerateFiles(folder, "Ficha del equipo *.html"))
        {
            try
            {
                File.Delete(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar la ficha antigua {old}: {ex.Message}");
            }
        }
    }

    private static string Render(MachineSheet sheet, HealthReport? health, DateTime date)
    {
        // El informe es para enseñarlo (por ejemplo, al vender el equipo): no lleva el nombre del equipo, ni números
        // de serie, ni claves, ni datos de red. Los datos de la ficha salen de ReportValue, que ya los excluye; los
        // títulos, subtítulos, notas y el chequeo se escriben tal cual (en el chequeo, sin los detalles privados).
        // Por si algún dato privado acabase en uno de esos textos, Hide lo tapa al final.
        var html = new StringBuilder();
        var summary = Info.JoinParts(
            FieldValue(sheet, "procesador", "Modelo"),
            FieldValue(sheet, "memoria", "Total") is { Length: > 0 } memory ? $"{memory} de RAM" : "");
        var chips = new List<(string Text, string Class)>
        {
            (FieldValue(sheet, "equipo", "Tipo"), ""),
            (FieldValue(sheet, "licencia", "Edición instalada"), ""),
            (sheet.License.Headline, Tone(sheet.License.HeadlineTone)),
            (FieldValue(sheet, "licencia", "Edición de esa clave") is { Length: > 0 } keyEdition ? $"Clave de {keyEdition} en la placa" : "", ""),
        };

        html.Append($$"""
            <!doctype html>
            <html lang="es">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="generator" content="Overhaul {{E(AppInfo.Version)}}">
            <title>Ficha técnica · {{E(sheet.ManufacturerModel)}}</title>
            <style>{{Css}}</style>
            </head>
            <body>
            <main class="page">
            <header class="hero">
              <div>
                <p class="eyebrow">Ficha técnica</p>
                <h1>{{E(sheet.ManufacturerModel)}}</h1>
                <p class="model">{{E(summary)}}</p>
                <div class="chips">

            """);
        foreach (var (text, cssClass) in chips.Where(c => c.Text.Length > 0))
        {
            html.Append($"      <span class=\"chip {cssClass}\">{E(text)}</span>\n");
        }
        html.Append($$"""
                </div>
              </div>
              <div class="hero-side">
                <p>{{E(Info.Capitalize(date.ToString("dddd, d 'de' MMMM 'de' yyyy", Info.Spanish)))}}<br>a las {{date:HH:mm}}</p>
                <button class="print" type="button" onclick="window.print()">Imprimir o guardar como PDF</button>
              </div>
            </header>

            """);

        Card(html, sheet.License, "wide license");
        html.Append("<div class=\"cards\">\n");
        foreach (var section in sheet.Sections) Card(html, section);
        html.Append("</div>\n");
        HealthCard(html, health);

        html.Append("<footer>");
        html.Append($"Generado con Overhaul {E(AppInfo.Version)} el {date:dd/MM/yyyy}.<br>");
        html.Append("Sin datos personales: no incluye claves de Windows, números de serie, direcciones de red ni el nombre del equipo.");
        html.Append("</footer>\n</main>\n</body>\n</html>\n");
        return Hide(html.ToString(), sheet);
    }

    /// <summary>
    /// Red de seguridad: si un dato privado de la ficha (número de serie, MAC, IP, clave…), el nombre del equipo o el
    /// del usuario aparece en el informe, se tapa. Solo valores completos (no dentro de otra palabra) de 5 caracteres o más.
    /// </summary>
    private static string Hide(string html, MachineSheet sheet)
    {
        var values = sheet.PrivateValues()
            .Append(Environment.MachineName)
            .Append(Environment.UserName)
            .Where(v => v.Length >= 5)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            var pattern = new Regex($@"(?<![\w-]){Regex.Escape(E(value))}(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!pattern.IsMatch(html)) continue;
            Log.Warning("El informe llevaba un dato privado de la ficha: se ha tapado.");
            html = pattern.Replace(html, "•••••");
        }
        return html;
    }

    /// <summary>El valor de un dato tal y como puede salir en el informe (vacío si no existe o es privado).</summary>
    private static string FieldValue(MachineSheet sheet, string sectionId, string name)
    {
        var section = sectionId == sheet.License.Id ? sheet.License : sheet.Sections.FirstOrDefault(s => s.Id == sectionId);
        return section?.Groups.SelectMany(g => g.Fields).FirstOrDefault(f => f.Name == name)?.ReportValue ?? "";
    }

    private static void Card(StringBuilder html, SheetSection section, string extraClass = "")
    {
        html.Append($"<section class=\"card {extraClass}\">\n<h2>{E(section.Title)}</h2>\n");
        if (section.HasHeadline) html.Append($"<p class=\"headline {Tone(section.HeadlineTone)}\">{E(section.Headline)}</p>\n");

        foreach (var group in section.Groups)
        {
            // Solo los datos que pueden salir en el informe; un bloque que se queda sin nada que enseñar, no aparece.
            var fields = group.Fields.Where(f => f.ReportValue is not null).ToList();
            if (fields.Count == 0 && !group.HasTitle && !group.HasSubtitle) continue;

            html.Append("<div class=\"group\">");
            if (group.HasTitle) html.Append($"<h3>{E(group.Title)}</h3>");
            if (group.HasSubtitle) html.Append($"<p class=\"sub\">{E(group.Subtitle)}</p>");
            if (fields.Count > 0)
            {
                html.Append("<dl>");
                foreach (var field in fields)
                {
                    var attribute = Tone(field.Tone) is { Length: > 0 } tone ? $" class=\"{tone}\"" : "";
                    html.Append($"<dt>{E(field.Name)}</dt><dd{attribute}>{E(field.ReportValue!).Replace("\n", "<br>")}</dd>");
                }
                html.Append("</dl>");
            }
            html.Append("</div>\n");
        }

        if (section.HasNote) html.Append($"<p class=\"note\">{E(section.Note)}</p>\n");
        html.Append("</section>\n");
    }

    private static void HealthCard(StringBuilder html, HealthReport? health)
    {
        html.Append("<section class=\"card wide\">\n<h2>Estado del equipo</h2>\n");
        if (health is null)
        {
            html.Append("<p class=\"note\">Todavía no se ha hecho ningún chequeo de este equipo. Hazlo en Overhaul › Equipo › " +
                        "Estado del equipo y vuelve a guardar la ficha para incluirlo.</p>\n</section>\n");
            return;
        }

        var overall = health.Overall switch
        {
            HealthStatus.Good => "Todo está bien",
            HealthStatus.Warning => "Hay cosas que conviene vigilar",
            HealthStatus.Bad => "Hay problemas que conviene revisar",
            _ => "No hay datos suficientes",
        };
        html.Append($"<p class=\"headline {Status(health.Overall)}\">{E(overall)}</p>\n");
        html.Append($"<p class=\"sub\">Último chequeo: {health.Date:dd/MM/yyyy} a las {health.Date:HH:mm}</p>\n<div class=\"components\">\n");

        foreach (var component in health.Components)
        {
            html.Append("<div class=\"component\">");
            html.Append($"<div class=\"component-head\"><span class=\"badge {Status(component.Status)}\">" +
                        $"{E(HealthState.StatusText(component.Status))}</span><h3>{E(component.Title)}</h3></div>");
            html.Append($"<p>{E(component.Summary)}</p>");
            // Los datos de cada dispositivo («WD Blue SN5000 1TB · Desgaste») van juntos, bajo su nombre.
            foreach (var device in component.Metrics.GroupBy(m => SplitDevice(m.Name).Device))
            {
                if (device.Key.Length > 0) html.Append($"<h4>{E(device.Key)}</h4>");
                html.Append("<dl class=\"metrics\">");
                foreach (var metric in device) html.Append($"<dt>{E(SplitDevice(metric.Name).Label)}</dt><dd>{E(metric.Text)}</dd>");
                html.Append("</dl>");
            }
            if (component.Details.Count > 0)
            {
                html.Append("<ul class=\"details\">");
                foreach (var detail in component.Details) html.Append($"<li>{E(detail)}</li>");
                html.Append("</ul>");
            }
            html.Append("</div>\n");
        }
        html.Append("</div>\n</section>\n");
    }

    /// <summary>«WD Blue SN5000 1TB · Desgaste» → («WD Blue SN5000 1TB», «Desgaste»); sin « · », el dispositivo queda vacío.</summary>
    private static (string Device, string Label) SplitDevice(string name)
    {
        var separator = name.IndexOf(" · ", StringComparison.Ordinal);
        return separator > 0 ? (name[..separator], name[(separator + 3)..]) : ("", name);
    }

    private static string Tone(SheetTone tone) => tone switch
    {
        SheetTone.Good => "good",
        SheetTone.Warning => "warn",
        SheetTone.Bad => "bad",
        _ => "",
    };

    private static string Status(HealthStatus status) => status switch
    {
        HealthStatus.Good => "good",
        HealthStatus.Warning => "warn",
        HealthStatus.Bad => "bad",
        _ => "",
    };

    private static string E(string text) => WebUtility.HtmlEncode(text);

    private const string Css = """

        :root {
          color-scheme: light dark;
          --bg: #f3f5f8; --card: #ffffff; --text: #1a1d21; --muted: #5d6670; --line: #e2e6eb; --soft: #f1f3f6;
          --accent: #0a62c9;
          --good: #12733a; --good-bg: #e3f4e8; --warn: #935a00; --warn-bg: #fdf1d3; --bad: #b42318; --bad-bg: #fde7e5;
        }
        @media (prefers-color-scheme: dark) {
          :root {
            --bg: #101317; --card: #1a1e24; --text: #e7e9ec; --muted: #9ba4ae; --line: #2b3038; --soft: #222730;
            --accent: #6fb0ff;
            --good: #79d995; --good-bg: #183424; --warn: #f2c25b; --warn-bg: #3a2e14; --bad: #ff8b80; --bad-bg: #431f1c;
          }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--text);
          font: 14px/1.55 "Segoe UI Variable Text", "Segoe UI", system-ui, -apple-system, sans-serif; }
        .page { max-width: 1120px; margin: 0 auto; padding: 32px 24px 40px; }

        .hero { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 18px 32px; padding: 28px 32px;
          border-radius: 18px; color: #fff; background: linear-gradient(135deg, #0b3b8c 0%, #0a62c9 55%, #2f93ea 100%);
          box-shadow: 0 12px 32px rgba(10, 60, 140, .22); }
        .eyebrow { margin: 0 0 4px; font-size: 12px; font-weight: 600; letter-spacing: .09em; text-transform: uppercase; opacity: .8; }
        .hero h1 { margin: 0; font: 600 30px/1.2 "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif; overflow-wrap: anywhere; }
        .model { margin: 4px 0 0; font-size: 16px; opacity: .92; }
        .chips { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 18px; }
        .chip { display: inline-flex; align-items: center; gap: 6px; padding: 5px 12px; border-radius: 999px;
          background: rgba(255, 255, 255, .16); font-size: 13px; }
        .chip b { font-weight: 600; }
        .chip.good::before, .chip.warn::before, .chip.bad::before { content: ""; width: 8px; height: 8px; border-radius: 50%; }
        .chip.good::before { background: #6ee7a0; }
        .chip.warn::before { background: #ffd166; }
        .chip.bad::before { background: #ff8a80; }
        .hero-side { display: flex; flex-direction: column; align-items: flex-end; justify-content: space-between; gap: 16px;
          text-align: right; font-size: 13px; }
        .hero-side p { margin: 0; opacity: .9; }
        .print { font: inherit; font-weight: 600; color: #0b3b8c; background: #fff; border: 0; border-radius: 8px;
          padding: 9px 16px; cursor: pointer; }
        .print:hover { background: #e7f0fd; }

        .card { background: var(--card); border: 1px solid var(--line); border-radius: 14px; padding: 20px 22px;
          margin: 0 0 16px; break-inside: avoid; }
        .wide { margin-top: 18px; }
        .license { border-top: 4px solid var(--accent); }
        .cards { columns: 420px 2; column-gap: 16px; }
        .card h2 { display: flex; align-items: center; gap: 10px; margin: 0 0 12px; font-size: 16px; font-weight: 600; }
        .card h2::before { content: ""; width: 4px; height: 18px; border-radius: 2px; background: var(--accent); }

        .headline { display: flex; align-items: center; gap: 10px; margin: 0 0 14px; padding: 10px 14px; border-radius: 10px;
          font-size: 15px; font-weight: 600; background: var(--soft); }
        .headline::before { content: "i"; display: grid; place-items: center; flex: none; width: 22px; height: 22px;
          border-radius: 50%; font-size: 13px; color: var(--card); background: var(--muted); }
        .headline.good { color: var(--good); background: var(--good-bg); }
        .headline.good::before { content: "✓"; background: var(--good); }
        .headline.warn { color: var(--warn); background: var(--warn-bg); }
        .headline.warn::before { content: "!"; background: var(--warn); }
        .headline.bad { color: var(--bad); background: var(--bad-bg); }
        .headline.bad::before { content: "✕"; background: var(--bad); }

        .group + .group { margin-top: 14px; padding-top: 14px; border-top: 1px solid var(--line); }
        .group h3, .component h3 { margin: 0; font-size: 14px; font-weight: 600; }
        .sub { margin: 2px 0 0; color: var(--muted); font-size: 13px; }
        dl { display: grid; grid-template-columns: fit-content(45%) 1fr; gap: 5px 18px; margin: 10px 0 0; }
        .metrics { grid-template-columns: 1fr auto; gap: 4px 16px; margin-top: 6px; }
        .metrics dd { text-align: right; white-space: nowrap; font-variant-numeric: tabular-nums; }
        .component h4 { margin: 12px 0 0; padding-top: 10px; border-top: 1px solid var(--line); font-size: 13px; font-weight: 600; }
        dt { color: var(--muted); }
        dd { margin: 0; font-weight: 500; overflow-wrap: anywhere; }
        dd.good { color: var(--good); }
        dd.warn { color: var(--warn); }
        dd.bad { color: var(--bad); }
        .note { margin: 14px 0 0; padding: 10px 12px; border-radius: 8px; background: var(--soft); color: var(--muted); font-size: 13px; }

        .components { display: grid; grid-template-columns: repeat(auto-fill, minmax(300px, 1fr)); gap: 12px; margin-top: 14px; }
        .component { border: 1px solid var(--line); border-radius: 10px; padding: 12px 14px; break-inside: avoid; }
        .component-head { display: flex; align-items: center; gap: 8px; }
        .component p { margin: 6px 0 0; }
        .badge { padding: 1px 9px; border-radius: 999px; font-size: 12px; font-weight: 600; color: var(--muted); background: var(--soft); }
        .badge.good { color: var(--good); background: var(--good-bg); }
        .badge.warn { color: var(--warn); background: var(--warn-bg); }
        .badge.bad { color: var(--bad); background: var(--bad-bg); }
        .details { margin: 8px 0 0; padding-left: 18px; color: var(--muted); font-size: 13px; }

        footer { margin-top: 24px; text-align: center; color: var(--muted); font-size: 12px; }

        @media (max-width: 640px) {
          .page { padding: 16px 12px 28px; }
          .hero { padding: 22px; }
          .hero-side { align-items: flex-start; text-align: left; }
          dl { grid-template-columns: 1fr; gap: 0; }
          dd { margin-bottom: 6px; }
        }
        @media print {
          :root {
            --bg: #fff; --card: #fff; --text: #111; --muted: #555; --line: #d5d9de; --soft: #f2f4f6; --accent: #0a62c9;
            --good: #12733a; --good-bg: #e3f4e8; --warn: #935a00; --warn-bg: #fdf1d3; --bad: #b42318; --bad-bg: #fde7e5;
          }
          body { font-size: 12px; }
          .page { max-width: none; padding: 0; }
          .hero { box-shadow: none; }
          .hero, .headline, .badge, .note, .chip { -webkit-print-color-adjust: exact; print-color-adjust: exact; }
          .print { display: none; }
          .card { border-radius: 10px; }
        }

        """;
}
