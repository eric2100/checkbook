using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ChequeWorkbench.Avalonia;

internal enum FieldKind { ChequeDate, Payee, Amount, Words, StubDate, StubPayee, Memo, Text, Date }
internal sealed record ReportField(string Key, string Label, FieldKind Kind);
internal sealed record PreviewField(string Label, string Value);
internal sealed record PreviewPage(int Width, int Height, int PaperCode, int Width10, int Height10, PreviewField[] Fields, bool Landscape = false);
internal sealed record PrinterCatalog(string[] Printers, string DefaultPrinter);
internal sealed record PrinterChoice(string Key, string Label);
internal sealed record PrinterPaper(string Key, string Label, int Width10, int Height10);
internal sealed record PrinterOptions(PrinterChoice[] Media, PrinterChoice[] Trays, PrinterPaper[]? Papers = null);
internal sealed record PrintSettings(bool Direct, string Color, string Media, string Tray, string Paper = "");
internal sealed record PrintResult(bool Printed, string? Printer);

internal static class ReportClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // Free Pascal 3.2.2 can misread adjacent Unicode escapes in Chinese paths and text.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly SemaphoreSlim InputLock = new(1, 1);
    private static ReportField[]? builtIn;
    private static (string Path, string Digest, ReportField[] Fields)? lastTemplate;

    public static async Task<ReportField[]> Inputs(string layout)
    {
        await InputLock.WaitAsync();
        try
        {
            if (layout.Length == 0)
            {
                builtIn ??= await ReadInputs(layout);
                return (ReportField[])builtIn.Clone();
            }

            // Keep the file stable while the bridge reads it. A replacement can retain the old timestamp.
            var path = Path.GetFullPath(layout);
            using var file = File.OpenRead(path);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(file));
            if (lastTemplate is not { } cached || cached.Path != path || cached.Digest != digest)
                lastTemplate = (path, digest, await ReadInputs(path));
            return (ReportField[])lastTemplate.Value.Fields.Clone();
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("找不到這個銀行版型。請重新匯入。", error);
        }
        finally { InputLock.Release(); }
    }

    private static async Task<ReportField[]> ReadInputs(string layout)
    {
        var result = await Run("inputs", layout, timeout: TimeSpan.FromSeconds(30));
        return result.GetProperty("fields").Deserialize<ReportField[]>(Json)
            ?? throw new InvalidOperationException("無法讀取版型欄位。");
    }

    private static readonly SemaphoreSlim BridgeLock = new(1, 1);
    private static FileStream? bridgeFile;

    private static async Task<string> GetBridge()
    {
        await BridgeLock.WaitAsync();
        try
        {
            if (bridgeFile is not null) return bridgeFile.Name;

            var folder = Directory.CreateTempSubdirectory("ChequeBridge-");
            var path = Path.Combine(folder.FullName, "ReportBridge.exe");
            try
            {
                using var binary = typeof(ReportClient).Assembly.GetManifestResourceStream("ReportBridge.exe")
                    ?? throw new InvalidOperationException("找不到報表元件，請使用 Build.ps1 建置。");
                await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await binary.CopyToAsync(target);
                // Prevent replacement while the application is using this copy.
                bridgeFile = File.OpenRead(path);
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    bridgeFile.Dispose();
                    Cleanup(folder);
                };
                return path;
            }
            catch
            {
                Cleanup(folder);
                throw;
            }
        }
        finally { BridgeLock.Release(); }
    }

    internal static void Cleanup(DirectoryInfo folder)
    {
        try { folder.Delete(recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A temporary file held by the driver must not turn a successful print into a failure.
            Trace.TraceWarning("Temporary folder cleanup failed: {0}", error.Message);
        }
    }

    public static async Task<JsonElement> Run(string operation, string layout, Cheque? cheque = null,
        string destination = "", long ownerWindow = 0, string? preferredPrinter = null, TimeSpan? timeout = null,
        string? designScan = null, ScanPlacement? scanPlacement = null, PrintSettings? printSettings = null)
    {
        cheque ??= new();
        var folder = Directory.CreateTempSubdirectory("ChequeReport-");
        try
        {
            var bridge = await GetBridge();
            var request = Path.Combine(folder.FullName, "request.json");
            var response = Path.Combine(folder.FullName, "response.json");
            await File.WriteAllTextAsync(request, JsonSerializer.Serialize(new
            {
                operation, layout, destination, ownerWindow, preferredPrinter = preferredPrinter ?? "",
                designScan = designScan ?? "", scanPlacement, printSettings,
                cheque.StubDate, cheque.ChequeDate,
                cheque.StubPayee, cheque.Payee, cheque.Memo, cheque.Amount, cheque.AmountWords, cheque.Extra
            }, Json));
            var start = new ProcessStartInfo(bridge);
            start.ArgumentList.Add(request);
            start.ArgumentList.Add(response);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("無法開啟報表元件。");
            using var deadline = timeout is { } duration ? new CancellationTokenSource(duration) : null;
            try { await process.WaitForExitAsync(deadline?.Token ?? CancellationToken.None); }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
                throw new TimeoutException(operation is "printers" or "printer-options"
                    ? "讀取印表機逾時。" : "讀取報表逾時，請重新開啟版型或預覽。");
            }
            if (process.ExitCode != 0 || !File.Exists(response))
                throw new InvalidOperationException($"報表元件執行失敗（{process.ExitCode}）。");

            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(response));
            if (result.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException(error.GetString());
            return result.RootElement.Clone();
        }
        finally { Cleanup(folder); }
    }

    public static async Task<PreviewPage> PreparePreview(string layout, Cheque entry, string imageFile)
    {
        var reply = await Run("prepare-preview", layout, entry, imageFile, timeout: TimeSpan.FromSeconds(30));
        return reply.Deserialize<PreviewPage>(Json) ?? throw new InvalidOperationException("無法讀取預覽。");
    }

    public static async Task<PrinterCatalog> GetPrinters()
    {
        var reply = await Run("printers", "", timeout: TimeSpan.FromSeconds(8));
        return reply.Deserialize<PrinterCatalog>(Json) ?? throw new InvalidOperationException("無法讀取印表機清單。");
    }

    public static async Task<PrinterOptions> GetPrinterOptions(string printer)
    {
        var reply = await Run("printer-options", "", preferredPrinter: printer, timeout: TimeSpan.FromSeconds(8));
        return reply.Deserialize<PrinterOptions>(Json) ?? throw new InvalidOperationException("無法讀取印表機的紙張設定。");
    }

    public static async Task<PrintResult> Print(string layout, Cheque entry, IntPtr ownerWindow, string? preferredPrinter,
        PrintSettings? settings = null)
    {
        var reply = await Run("print", layout, entry, ownerWindow: ownerWindow.ToInt64(), preferredPrinter: preferredPrinter,
            printSettings: settings);
        return reply.Deserialize<PrintResult>(Json) ?? throw new InvalidOperationException("無法讀取列印結果。");
    }
}
