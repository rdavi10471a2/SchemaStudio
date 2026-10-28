using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ExcedeDictionaryImporter.Configuration;
using ExcedeDictionaryImporter.Data;
using ExcedeDictionaryImporter.Parsing;

namespace ExcedeDictionaryImporter;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        ConnectionBox.Text = AppSettings.Current.IntegrationsConnectionString;
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        ConnectionStatus.Foreground = Brushes.Black;
        ConnectionStatus.Text = "Testing…";
        try
        {
            await new ExcedeDictionaryRepository(ConnectionBox.Text.Trim()).TestConnectionAsync();
            ConnectionStatus.Foreground = Brushes.SeaGreen;
            ConnectionStatus.Text = "Connection succeeded.";
        }
        catch (Exception ex)
        {
            ConnectionStatus.Foreground = Brushes.IndianRed;
            ConnectionStatus.Text = "Failed: " + ex.Message;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.SaveConnectionString(ConnectionBox.Text.Trim());
        ConnectionStatus.Foreground = Brushes.SeaGreen;
        ConnectionStatus.Text = "Saved.";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select the EXCEDE data-dictionary HTML",
            Filter = "HTML files (*.html;*.htm)|*.html;*.htm|All files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            FilePathBox.Text = dialog.FileName;
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var path = FilePathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Status("Pick a dictionary HTML file first.", error: true);
            return;
        }

        var connectionString = ConnectionBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Status("Enter the VVGBI_Integrations connection first.", error: true);
            return;
        }

        ImportButton.IsEnabled = false;
        Progress.IsIndeterminate = true;
        LogBox.Clear();
        try
        {
            Status("Reading and parsing…");
            var html = await Task.Run(() => ReadDictionaryHtml(path));
            var parsed = await Task.Run(() => ExcedeDictionaryParser.Parse(html));
            Log($"Parsed {parsed.Tables.Count} tables and {parsed.Columns.Count} columns (views skipped).");
            var sensitiveCount = parsed.Columns.Count(c => c.IsSensitive);
            var flagCount = parsed.Columns.Count(c => c.IsFlag);
            var ternaryCount = parsed.Columns.Count(c => c.IsTernary);
            Log($"Detected {sensitiveCount} sensitive (SPI) and {flagCount} flag column(s) ({ternaryCount} tri-state).");

            var repo = new ExcedeDictionaryRepository(connectionString);

            Status("Ensuring schema (tables, TVP types, merge procs)…");
            await repo.EnsureSchemaAsync();
            Log("Schema ensured in VVGBI_Integrations.");

            Status("Merging tables…");
            var tableRows = await repo.MergeTablesAsync(parsed.Tables);
            Log($"Excede_Tables merge affected {tableRows} row(s).");

            Status("Merging columns…");
            var columnRows = await repo.MergeColumnsAsync(parsed.Columns);
            Log($"Excede_Columns merge affected {columnRows} row(s).");

            Status($"Done — {parsed.Tables.Count} tables, {parsed.Columns.Count} columns imported.");
        }
        catch (Exception ex)
        {
            Log("ERROR: " + ex.Message);
            Status("Import failed: " + ex.Message, error: true);
        }
        finally
        {
            Progress.IsIndeterminate = false;
            ImportButton.IsEnabled = true;
        }
    }

    private void Status(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = error ? Brushes.IndianRed : Brushes.SeaGreen;
    }

    private void Log(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    // The vendor dictionary HTML is tool-generated and may be Windows-1252 (e.g. an em-dash is byte 0x97) with
    // no charset or BOM, so File.ReadAllText's UTF-8 assumption turns those bytes into U+FFFD (the replacement
    // glyph). Honor a BOM when present, read as UTF-8 only when the bytes are valid UTF-8, and fall back to
    // Windows-1252 so the real punctuation converts into the (now nvarchar) catalog.
    private static string ReadDictionaryHtml(string path)
    {
        var bytes = File.ReadAllBytes(path);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return DecodeWindows1252(bytes);
        }
    }

    // Windows-1252 -> Unicode without the System.Text.Encoding.CodePages package. Bytes map 1:1 to code points
    // except 0x80-0x9F, which carry cp1252's typographic punctuation (em-dash 0x97 -> U+2014, etc.). The five
    // undefined slots (0x81, 0x8D, 0x8F, 0x90, 0x9D) pass through unchanged.
    private static string DecodeWindows1252(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            int b = bytes[i];
            chars[i] = b is < 0x80 or > 0x9F ? (char)b : b switch
            {
                0x80 => '€', 0x82 => '‚', 0x83 => 'ƒ', 0x84 => '„',
                0x85 => '…', 0x86 => '†', 0x87 => '‡', 0x88 => 'ˆ',
                0x89 => '‰', 0x8A => 'Š', 0x8B => '‹', 0x8C => 'Œ',
                0x8E => 'Ž', 0x91 => '‘', 0x92 => '’', 0x93 => '“',
                0x94 => '”', 0x95 => '•', 0x96 => '–', 0x97 => '—',
                0x98 => '˜', 0x99 => '™', 0x9A => 'š', 0x9B => '›',
                0x9C => 'œ', 0x9E => 'ž', 0x9F => 'Ÿ',
                _ => (char)b
            };
        }
        return new string(chars);
    }
}
