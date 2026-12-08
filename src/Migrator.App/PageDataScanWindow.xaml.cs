using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using Migrator.Core.Migration;

namespace Migrator.App;

/// <summary>Shows the result of a Page Data scan: distinct templates and every component, with CSV export.</summary>
public partial class PageDataScanWindow : Window
{
    private readonly PageDataScanResult _result;
    private readonly IReadOnlyList<PageDataTemplateSummary> _summary;
    private readonly Action<string> _log;

    public PageDataScanWindow(PageDataScanResult result, string rootPath, string folderName, Action<string> log)
    {
        InitializeComponent();
        _result = result;
        _summary = result.Summary;
        _log = log;

        var unmapped = _summary.Count(s => s.OptimizelyType == PageDataScanner.NotMapped);
        HeaderText.Text =
            $"{rootPath}  —  {result.FolderCount} '{folderName}' folders, {result.Components.Count} components, " +
            $"{_summary.Count} templates ({unmapped} not mapped).";
        SummaryGrid.ItemsSource = _summary;
        ComponentsGrid.ItemsSource = result.Components;
    }

    private void ExportSummary_Click(object sender, RoutedEventArgs e) =>
        Export("page-data-templates", "TemplateName,Count,OptimizelyType,TemplateId,TemplatePath,ExamplePath",
            _summary.Select(s => new[]
            {
                s.TemplateName, s.Count.ToString(), s.OptimizelyType, s.TemplateId.ToString("B").ToUpperInvariant(),
                s.TemplatePath, s.ExamplePath
            }));

    private void ExportComponents_Click(object sender, RoutedEventArgs e) =>
        Export("page-data-components", "Page,Component,TemplateName,OptimizelyType,TemplateId,TemplatePath,ItemPath,ItemId",
            _result.Components.Select(c => new[]
            {
                c.Page, c.Component, c.TemplateName, c.OptimizelyType, c.TemplateId.ToString("B").ToUpperInvariant(),
                c.TemplatePath, c.ItemPath, c.ItemId.ToString("B").ToUpperInvariant()
            }));

    private void Export(string baseName, string header, IEnumerable<string[]> rows)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "CSV|*.csv",
            FileName = $"{baseName}-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        var sb = new StringBuilder().AppendLine(header);
        foreach (var row in rows)
            sb.AppendLine(string.Join(',', row.Select(Csv)));
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        _log($"Page Data scan exported: {dlg.FileName}");
    }

    private static string Csv(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny(['"', ',', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
