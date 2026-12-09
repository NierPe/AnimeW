using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Media;
using AnimeW.Services;
using Java.Nio;

namespace AnimeW.Android;

/// <summary>
/// Remuxea MPEG-TS a MP4 sin recodificar usando MediaExtractor + MediaMuxer.
/// Se registra como hook de HlsSession para que las descargas HLS queden en .mp4
/// aunque el origen no traiga pista de audio separada.
/// </summary>
public static class TsMp4Remuxer
{
    public static void Register() => HlsSession.PlatformRemuxHook = TryRemuxAsync;

    public static Task<bool> TryRemuxAsync(string inputPath, string outputPath, CancellationToken ct)
        => Task.Run(() => Remux(inputPath, outputPath, ct), ct);

    private static bool Remux(string inputPath, string outputPath, CancellationToken ct)
    {
        var tmp = outputPath + ".part";
        MediaExtractor? video = null;
        MediaExtractor? audio = null;
        MediaMuxer? muxer = null;

        try
        {
            video = new MediaExtractor();
            video.SetDataSource(inputPath);

            var videoTrack = -1;
            var audioTrack = -1;
            for (var i = 0; i < video.TrackCount; i++)
            {
                var mime = video.GetTrackFormat(i).GetString(MediaFormat.KeyMime) ?? string.Empty;
                if (videoTrack < 0 && mime.StartsWith("video/", StringComparison.Ordinal))
                {
                    videoTrack = i;
                }
                else if (audioTrack < 0 && mime.StartsWith("audio/", StringComparison.Ordinal))
                {
                    audioTrack = i;
                }
            }

            if (videoTrack < 0)
            {
                return false;
            }

            var videoFormat = video.GetTrackFormat(videoTrack);
            video.SelectTrack(videoTrack);

            MediaFormat? audioFormat = null;
            if (audioTrack >= 0)
            {
                audio = new MediaExtractor();
                audio.SetDataSource(inputPath);
                audio.SelectTrack(audioTrack);
                audioFormat = audio.GetTrackFormat(audioTrack);
            }

            muxer = new MediaMuxer(tmp, MuxerOutputType.Mpeg4);
            var outVideo = muxer.AddTrack(videoFormat);
            var outAudio = audioFormat is null ? -1 : muxer.AddTrack(audioFormat);

            muxer.Start();

            // Un buffer fijo de 2 MB truncaba muestras 4K: se usa el tamaño
            // declarado por el extractor, con un mínimo de 2 MB y tope de 64 MB.
            var bufferSize = Math.Max(
                ResolveSampleBufferSize(videoFormat),
                audioFormat is null ? 0 : ResolveSampleBufferSize(audioFormat));
            var buffer = ByteBuffer.AllocateDirect(bufferSize);
            var info = new MediaCodec.BufferInfo();

            var videoTime = video.SampleTime;
            var audioTime = audio?.SampleTime ?? -1;

            while (videoTime >= 0 || audioTime >= 0)
            {
                ct.ThrowIfCancellationRequested();

                var takeVideo = videoTime >= 0 && (audioTime < 0 || videoTime <= audioTime);
                var extractor = takeVideo ? video : audio!;
                var outTrack = takeVideo ? outVideo : outAudio;

                buffer.Clear();
                var size = extractor.ReadSampleData(buffer, 0);
                if (size < 0)
                {
                    if (takeVideo)
                    {
                        videoTime = -1;
                    }
                    else
                    {
                        audioTime = -1;
                    }
                    continue;
                }

                info.Offset = 0;
                info.Size = size;
                info.PresentationTimeUs = extractor.SampleTime;
                info.Flags = (extractor.SampleFlags & MediaExtractorSampleFlags.Sync) != 0
                    ? MediaCodecBufferFlags.KeyFrame
                    : MediaCodecBufferFlags.None;

                muxer.WriteSampleData(outTrack, buffer, info);
                extractor.Advance();

                if (takeVideo)
                {
                    videoTime = video.SampleTime;
                }
                else
                {
                    audioTime = audio!.SampleTime;
                }
            }

            muxer.Stop();
            muxer.Release();
            muxer = null;

            if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0)
            {
                return false;
            }

            File.Move(tmp, outputPath, overwrite: true);
            return true;
        }
        catch
        {
            try { muxer?.Release(); } catch { }
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }
            throw;
        }
        finally
        {
            try { video?.Release(); } catch { }
            try { audio?.Release(); } catch { }
        }
    }

    private static int ResolveSampleBufferSize(MediaFormat format)
    {
        const int minSize = 2 * 1024 * 1024;
        const int maxSize = 64 * 1024 * 1024;
        try
        {
            const string maxInputKey = "max-input-size";
            if (format.ContainsKey(maxInputKey))
            {
                var declared = format.GetInteger(maxInputKey);
                if (declared > 0)
                {
                    return Math.Clamp(declared, minSize, maxSize);
                }
            }
        }
        catch
        {
        }
        return 8 * 1024 * 1024;
    }
}
