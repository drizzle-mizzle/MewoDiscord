using System.Diagnostics;
using MewoDiscord.Infrastructure;

namespace MewoDiscord.Media.Analysis;

internal record SheetImage(ulong MessageId, int Number, string Url, ulong AuthorId = 0, ulong FileId = 0);

internal record ImageSheet(byte[] Jpeg, int Columns, IReadOnlyList<SheetImage> Cells, string Prefix)
{
    internal static async Task<ImageSheet?> RenderAsync(IReadOnlyList<SheetImage> images, HttpClient http,
        VideoDownloadBudget budget, string prefix)
    {
        if (images.Count is < 1 or > 10)
        {
            return null;
        }

        using var workspace = await MediaWorkspace.TryAcquireAsync(MediaWorkspace.ConvertGrace, "собираю коллаж");
        if (workspace == null)
        {
            return null;
        }

        var elapsed = Stopwatch.StartNew();
        var input = workspace.PathFor("source.media");
        var cells = new List<SheetImage>();
        var single = images.Count == 1;
        var width = single ? 1024 : 384;
        var height = single ? 1024 : 320;
        foreach (var image in images)
        {
            if (workspace.Measure()?.RemainingBytes is not { } space || space <= 6 * 1024 * 1024 ||
                budget.Remaining == 0 || elapsed.Elapsed.TotalSeconds >= 25)
            {
                break;
            }

            var limit = Math.Min(budget.Remaining, space - 6 * 1024 * 1024);
            var timeout = TimeSpan.FromSeconds(Math.Min(8, 25 - elapsed.Elapsed.TotalSeconds));
            if (!MediaDownload.Allowed(image.Url) ||
                await MediaDownload.SaveAsync(http, image.Url, input, limit, timeout, budget) != null)
            {
                MediaWorkspace.Delete(input);
                continue;
            }

            // Декодируем по одному оригиналу. Повреждённые файлы не занимают ячейку.
            var target = workspace.PathFor($"cell-{cells.Count}.jpg");
            var scale = $"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1";
            var filter = single ? scale : scale + $",pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black";
            // Индекс присваивается после отбраковки предыдущих файлов, до сборки сетки.
            filter += $",pad=iw:ih+36:0:36:black,drawtext=text='{prefix}{cells.Count + 1}':x=8:y=4:fontsize=26:fontcolor=white";
            var ok = await EncodeAsync(input, target, filter, single: true);
            MediaWorkspace.Delete(input);
            if (ok)
            {
                cells.Add(image);
            }
            else
            {
                MediaWorkspace.Delete(target);
            }
        }

        if (cells.Count == 0)
        {
            return null;
        }

        var columns = (int)Math.Ceiling(Math.Sqrt(cells.Count));
        var result = workspace.PathFor("cell-0.jpg");
        if (cells.Count > 1)
        {
            var rows = (cells.Count + columns - 1) / columns;
            var filter = $"tile={columns}x{rows}:nb_frames={cells.Count}:padding=2";
            result = workspace.PathFor("sheet.jpg");
            if (!await EncodeAsync(workspace.PathFor("cell-%d.jpg"), result, filter, single: false))
            {
                return null;
            }
        }

        return new ImageSheet(await File.ReadAllBytesAsync(result), columns, cells, prefix);
    }

    private static async Task<bool> EncodeAsync(string input, string target, string filter, bool single)
    {
        var result = await ProcessRunner.RunAsync(AppConfig.FfmpegPath,
            [
                "-nostdin", "-v", "error", "-y", "-threads", "1", "-filter_threads", "1",
                "-protocol_whitelist", "file", "-max_pixels", "16777216",
                "-format_whitelist", single ? "jpeg_pipe,png_pipe,webp_pipe,gif,apng" : "image2",
                "-i", input, "-an", "-sn", "-dn", "-vf", filter, "-frames:v", "1",
                "-threads", "1", "-q:v", "3", target
            ], TimeSpan.FromSeconds(5));
        return result.Ok && new FileInfo(target) is { Exists: true, Length: > 0 and <= 3 * 1024 * 1024 };
    }
}
