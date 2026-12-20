using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Teaching.App;

internal sealed record CameraFrame(BitmapSource Image, string Epoch, long Sequence, long Continuity)
{
    internal long ReceivedAt { get; } = Stopwatch.GetTimestamp();
    internal long RequestStartedAt { get; init; } = Stopwatch.GetTimestamp();
    internal StickerRegion[] StickerRegions { get; init; } = [];
    internal Point[]? ObservedStickerCenters { get; init; }
    internal bool PreviewOnly { get; init; }
    public bool IsFresh => Stopwatch.GetElapsedTime(ReceivedAt) <= TimeSpan.FromSeconds(1.5);
}

internal sealed record CameraUpdate(CameraFrame? Frame, string? Problem, long Continuity = 0)
{
    public static CameraUpdate Waiting { get; } = new(null, null);
    public CameraFrame? Preview { get; init; }
    internal long? TransientProblemSince { get; init; }
    public CameraFrame? DisplayFrame => Problem is null && Frame is { IsFresh: true } ? Frame
        : Preview is { IsFresh: true } ? Preview : null;

    internal string? OperatorProblem
    {
        get
        {
            var stale = Problem is null && Frame is { IsFresh: false };
            var since = stale ? Frame!.ReceivedAt : TransientProblemSince;
            if (since is long timestamp && Stopwatch.GetElapsedTime(timestamp) < TimeSpan.FromSeconds(3))
                return CameraFeed.CheckingStatus;
            return stale ? CameraFeed.StaleStatus : Problem;
        }
    }
}

internal sealed class CameraFeed : IDisposable
{
    private const int MaximumJpegBytes = 8 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly CancellationTokenSource cancellation = new();
    internal const string MarkersMissing = "보정 기준 대기 · 작업대 스티커 A–D가 모두 보이는지 확인하세요.";
    internal const string StickerPreviewStatus = "스티커 가림 · 보정 갱신 대기";
    internal const string CheckingStatus = "영상 수신 확인 중";
    internal const string StaleStatus = "카메라 영상 오래됨 · 새 프레임을 기다립니다.";
    private sealed record CalibrationBinding(CamCalibration? Model, string? Error);
    private readonly object bindingLock = new();
    private CalibrationBinding binding = new(null, null);
    private CameraUpdate update = CameraUpdate.Waiting;
    private CameraUpdate rawUpdate = CameraUpdate.Waiting;
    private readonly Task poll;

    public CameraFeed(string host, int port, string token)
    {
        var address = new UriBuilder(Uri.UriSchemeHttp, host, port, "frame.jpg").Uri;
        Source = address.AbsoluteUri;
        poll = Task.Run(() => PollAsync(address, token, cancellation.Token));
    }

    public string Source { get; }
    public CameraUpdate Snapshot => Volatile.Read(ref update);
    public CameraUpdate RawSnapshot => Volatile.Read(ref rawUpdate);

    public void ConfigureCalibration(CamCalibration? model, string? error = null)
    {
        lock (bindingLock)
        {
            Volatile.Write(ref binding, new(model, error));
            Volatile.Write(ref update, error is null ? CameraUpdate.Waiting : new(null, error));
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        _ = poll.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
    }

    private async Task PollAsync(Uri address, string token, CancellationToken stop)
    {
        CameraFrame? last = null;
        CameraFrame? lastProcessed = null;
        CameraFrame? lastAligned = null;
        CalibrationBinding? lastBinding = null;
        CameraUpdate corrected = CameraUpdate.Waiting;
        var continuity = 0L;
        var lastHealthyAt = Stopwatch.GetTimestamp();
        var recoveryFramesRemaining = 0;
        void Publish(string? problem, bool transient = false)
        {
            if (problem is null)
                lastHealthyAt = last!.ReceivedAt;
            else
            {
                if (RawSnapshot.Problem is null) continuity++;
                recoveryFramesRemaining = 2;
            }
            var raw = new CameraUpdate(last, problem, continuity)
                { TransientProblemSince = transient ? lastHealthyAt : null };
            Volatile.Write(ref rawUpdate, raw);
            var selected = Volatile.Read(ref binding);
            var result = raw;
            if (selected.Error is { } error)
                result = new(null, error, continuity);
            else if (selected.Model is { } model)
            {
                if (problem is not null || last is null || last.Continuity != continuity)
                    result = new(null, problem ?? "최신 보정 영상 대기", continuity)
                        { TransientProblemSince = raw.TransientProblemSince };
                else
                {
                    if (!ReferenceEquals(last, lastProcessed) || !ReferenceEquals(selected, lastBinding))
                    {
                        if (!ReferenceEquals(selected, lastBinding)) lastAligned = null;
                        corrected = CorrectFrame(last, model);
                        if (corrected.Frame is { } aligned)
                            lastAligned = aligned;
                        else if (corrected.Problem == MarkersMissing)
                            corrected = corrected with { Preview = CreateStickerPreview(last, model, lastAligned) };
                        lastProcessed = last;
                        lastBinding = selected;
                    }
                    result = corrected;
                }
            }
            lock (bindingLock)
                if (ReferenceEquals(selected, binding))
                    Volatile.Write(ref update, result);
        }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.Add("X-Teaching-Token", token);
                var requestStartedAt = Stopwatch.GetTimestamp();
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    requestTimeout.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var error = response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "카메라 인증 실패 · 연결 토큰을 확인하세요.",
                        HttpStatusCode.ServiceUnavailable => "카메라 프레임 대기 · USB 카메라를 확인하세요.",
                        _ => "카메라 응답 오류 · Pi 영상 서비스와 포트를 확인하세요.",
                    };
                    Publish(error, transient: (int)response.StatusCode >= 500);
                }
                else
                {
                    var epoch = GetHeader(response, "X-Camera-Epoch");
                    var sequenceText = GetHeader(response, "X-Frame-Sequence");
                    if (epoch is not { Length: > 0 and <= 80 }
                        || !long.TryParse(sequenceText, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
                        || sequence < 1)
                        throw new InvalidDataException();
                    if (last is null || last.Epoch != epoch || last.Sequence < sequence)
                    {
                        var image = await DecodeFrameAsync(response, requestTimeout.Token).ConfigureAwait(false);
                        if (last is { IsFresh: false })
                        {
                            if (RawSnapshot.Problem is null)
                                Publish(StaleStatus, transient: true);
                            else
                                recoveryFramesRemaining = 2;
                        }
                        if (last is not null && (last.Epoch != epoch || last.Image.PixelWidth != image.PixelWidth
                            || last.Image.PixelHeight != image.PixelHeight))
                        {
                            continuity++;
                            if (recoveryFramesRemaining > 0) recoveryFramesRemaining = 2;
                        }
                        last = new CameraFrame(image, epoch, sequence, continuity) { RequestStartedAt = requestStartedAt };
                        if (recoveryFramesRemaining > 0) recoveryFramesRemaining--;
                    }
                    if (!last.IsFresh)
                        Publish(StaleStatus, transient: true);
                    else if (recoveryFramesRemaining == 0)
                        Publish(null);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                Publish("카메라 연결 확인 · Pi 주소, 영상 포트와 USB를 확인하세요.", transient: true);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or FormatException
                or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                Publish("카메라 영상 형식 오류 · JPEG 설정을 확인하세요.");
            }

            try
            {
                await Task.Delay(RawSnapshot.Problem is null ? 90 : 330, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static CameraUpdate CorrectFrame(CameraFrame frame, CamCalibration model)
    {
        if (frame.Image.PixelWidth != model.Width || frame.Image.PixelHeight != model.Height)
            return new(null, "보정할 때의 영상 해상도와 다릅니다. 카메라 설정을 확인하세요.", frame.Continuity);
        try
        {
            var aligned = CameraCalibrationVision.Align(frame.Image, model.Stickers);
            if (aligned is null) return new(null, MarkersMissing, frame.Continuity);
            return new(frame with { Image = aligned.Image, StickerRegions = aligned.StickerRegions,
                ObservedStickerCenters = aligned.ObservedStickerCenters }, null, frame.Continuity);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(null, "카메라 보정 처리 오류 · " + ex.GetBaseException().Message, frame.Continuity);
        }
    }

    private static CameraFrame CreateStickerPreview(CameraFrame frame, CamCalibration model, CameraFrame? lastAligned)
    {
        var image = frame.Image;
        if (lastAligned is { ObservedStickerCenters: { } centers } && lastAligned.Epoch == frame.Epoch
            && lastAligned.Continuity == frame.Continuity)
        {
            try { image = CameraCalibrationVision.AlignPreview(image, centers, model.Stickers); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The current raw image is still usable as a preview when warping fails.
            }
        }
        // Keep live imagery separate from the registered frame used for coordinate selection and motion.
        return frame with { Image = image, PreviewOnly = true };
    }

    private static string? GetHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static async Task<BitmapSource> DecodeFrameAsync(HttpResponseMessage response, CancellationToken stop)
    {
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg"
            || response.Content.Headers.ContentLength is not long length || length is < 1 or > MaximumJpegBytes)
            throw new InvalidDataException();
        var data = new byte[(int)length];
        using var input = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
        await input.ReadExactlyAsync(data, stop).ConfigureAwait(false);
        using var stream = new MemoryStream(data, writable: false);
        var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        var image = decoder.Frames[0];
        if (image.PixelWidth is < 1 or > 4096 || image.PixelHeight is < 1 or > 4096)
            throw new InvalidDataException();

        // Normalize pixel density so Uniform layout and the original pixel map use the same aspect ratio.
        var rgb = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        var stride = rgb.PixelWidth * 3;
        var pixels = new byte[stride * rgb.PixelHeight];
        rgb.CopyPixels(pixels, stride, 0);
        var result = BitmapSource.Create(rgb.PixelWidth, rgb.PixelHeight, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        result.Freeze();
        return result;
    }
}
