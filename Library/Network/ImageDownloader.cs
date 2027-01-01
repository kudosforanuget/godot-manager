using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using Image = SixLabors.ImageSharp.Image;

namespace GodotManager.Library.Network;

public class ImageDownloader : IDisposable
{

    private DownloadInstance _download;
    private string _outputPath;

    public event EventHandler<string> DownloadCompleted;
    public event EventHandler DownloadCancelled;
    public event EventHandler DownloadFailed;

    public bool Started = false;
    public bool Finished = false;
    public string Tag = string.Empty;

    public ImageDownloader(Uri uri, string tag = "", string outputPath = "")
    {
        _download = new  DownloadInstance(uri);
        _outputPath = outputPath;

        _download.Cancelled += (sender, args) => DownloadCancelled?.Invoke(this, EventArgs.Empty);
        _download.Failed += (sender, args) => DownloadFailed?.Invoke(this, EventArgs.Empty);
        _download.Completed += async (sender, data) =>
        {
            string? tempPath = null;
            try
            {
                var memStream = new MemoryStream(data);
                if (_outputPath.GetExtension() == "")
                {
                    var format = await Image.DetectFormatAsync(memStream);
                    _outputPath += $".{format.FileExtensions.First()}";
                    memStream.Seek(0, SeekOrigin.Begin);
                }

                // A concurrent download of the same image may have finished first;
                // the file is already in place, so skip the write instead of racing
                // a replace against the readers that picked the file up.
                if (File.Exists(_outputPath))
                {
                    Finished = true;
                    DownloadCompleted?.Invoke(this, _outputPath);
                    return;
                }

                var path = _outputPath.GetBaseDir();
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);

                // Write to a unique temporary file first and then move it into place, so
                // concurrent downloads of the same image (e.g. the same author's avatar
                // shown on several article cards) don't collide while writing the target.
                tempPath = $"{_outputPath}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(tempPath, memStream.ToArray());
                // Moving over the target can transiently fail while a reader still
                // holds the previous file; retry briefly instead of dropping the image.
                const int maxAttempts = 4;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, _outputPath, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < maxAttempts)
                    {
                        await Task.Delay(100 * attempt);
                    }
                }
                tempPath = null;
                Finished = true;
                DownloadCompleted?.Invoke(this, _outputPath);
            }
            catch (Exception ex)
            {
                // The Completed handler is async void: an escaping exception would crash
                // the whole application, so report the failure through the event instead.
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch (Exception) { /* best-effort cleanup */ }
                }
                GD.PushError($"Failed to save downloaded image '{_outputPath}': {ex.Message}");
                DownloadFailed?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    public void DownloadImage()
    {
        Started = true;
        _download.StartDownload();
    }

    public void CancelDownload() => _download.CancelDownload();

    public void Dispose() => _download.Dispose();
}