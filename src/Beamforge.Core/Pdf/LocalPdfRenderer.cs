using System.Diagnostics;

namespace Beamforge.Core.Pdf;

public sealed record RenderedPage(int PageNumber, byte[] PngBytes);

/// <summary>
/// Renders PDF floor plan pages locally to PNG images using Windows 10/11 built-in Windows.Data.Pdf
/// before Gemini vision extraction. No external native PDF binary is required.
/// </summary>
public static class LocalPdfRenderer
{
    public static async Task<List<RenderedPage>> RenderPdfToPngPagesAsync(string pdfFilePath, string workDir, CancellationToken ct = default, uint? destinationWidthOverride = null)
    {
        var fullPdf = Path.GetFullPath(pdfFilePath);
        if (!File.Exists(fullPdf))
            throw new FileNotFoundException($"PDF file not found: {fullPdf}");

        var outDir = Path.Combine(workDir, $"pdf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);

        try
        {
            var scriptPath = Path.Combine(outDir, "render.ps1");
            var widthExpr = destinationWidthOverride.HasValue && destinationWidthOverride.Value > 0
                ? $"[uint32]{destinationWidthOverride.Value}"
                : "[uint32]([Math]::Min(3200, [Math]::Max(1600, $page.Size.Width * 2)))";
            var psScript = $$"""
                param([string]$PdfPath, [string]$OutDir)
                Add-Type -AssemblyName System.Runtime.WindowsRuntime
                $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
                $null = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
                $null = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]

                $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
                function Await($WinRtTask, $ResultType) {
                    $asTask = $asTaskGeneric.MakeGenericMethod($ResultType)
                    $netTask = $asTask.Invoke($null, @($WinRtTask))
                    $netTask.Wait(-1) | Out-Null
                    $netTask.Result
                }

                $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($PdfPath)) ([Windows.Storage.StorageFile])
                $pdf = Await ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
                for ($i = 0; $i -lt $pdf.PageCount; $i++) {
                    $page = $pdf.GetPage($i)
                    $stream = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
                    $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
                    $opts.DestinationWidth = {{widthExpr}}
                    $renderTask = $page.RenderToStreamAsync($stream, $opts)
                    $renderTask.AsTask().Wait()
                    $outPath = Join-Path $OutDir ("page_" + ($i + 1) + ".png")
                    $fs = [System.IO.File]::Create($outPath)
                    $netStream = [System.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream)
                    $netStream.Position = 0
                    $netStream.CopyTo($fs)
                    $fs.Dispose()
                    $stream.Dispose()
                    $page.Dispose()
                }
                Write-Output ("PAGES=" + $pdf.PageCount)
                """;
            await File.WriteAllTextAsync(scriptPath, psScript, ct);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" -PdfPath \"{fullPdf}\" -OutDir \"{outDir}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch local PDF renderer.");
            var stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Local PDF rendering failed (exit {proc.ExitCode}): {stderr}");
            }

            var pages = new List<RenderedPage>();
            var pngs = Directory.GetFiles(outDir, "page_*.png")
                .OrderBy(p => int.Parse(Path.GetFileNameWithoutExtension(p).Split('_')[1]))
                .ToList();

            for (int i = 0; i < pngs.Count; i++)
            {
                pages.Add(new RenderedPage(i + 1, await File.ReadAllBytesAsync(pngs[i], ct)));
            }

            if (pages.Count == 0)
                throw new InvalidOperationException("PDF contained zero renderable pages.");

            return pages;
        }
        finally
        {
            try { Directory.Delete(outDir, recursive: true); } catch { }
        }
    }
}
