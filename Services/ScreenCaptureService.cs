using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ScreenTranslator.Services;

public sealed class ScreenCaptureService
{
    private const int FingerWidth = 48;
    private const int FingerHeight = 16;

    /// <summary>
    /// Захватывает ТОЛЬКО указанный физический прямоугольник экрана напрямую через GDI BitBlt.
    /// Окна с WDA_EXCLUDEFROMCAPTURE при этом не попадают в захват.
    /// </summary>
    public Bitmap CaptureRegion(Rectangle physicalRect)
    {
        int width = Math.Max(2, physicalRect.Width);
        int height = Math.Max(2, physicalRect.Height);

        IntPtr desktopDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(desktopDc);
            hBitmap = NativeMethods.CreateCompatibleBitmap(desktopDc, width, height);
            oldObj = NativeMethods.SelectObject(memDc, hBitmap);

            NativeMethods.BitBlt(
                memDc, 0, 0, width, height,
                desktopDc, physicalRect.X, physicalRect.Y,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);

            using var raw = Image.FromHbitmap(hBitmap);
            var clone = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(clone);
            g.DrawImageUnscaled(raw, 0, 0);
            return clone;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                NativeMethods.SelectObject(memDc, oldObj);
            if (hBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memDc);
            if (desktopDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, desktopDc);
        }
    }

    /// <summary>
    /// Ультра-быстрый захват области напрямую в переиспользуемый BGRA-буфер (~1 мс, 0 лишних GDI+ копий и почти 0 GC).
    /// </summary>
    public bool CaptureRawBgra(Rectangle physicalRect, ref byte[]? buffer, out int width, out int height, out int stride)
    {
        width = Math.Max(2, physicalRect.Width);
        height = Math.Max(2, physicalRect.Height);
        stride = width * 4;
        int needed = stride * height;
        if (buffer is null || buffer.Length < needed)
            buffer = new byte[needed];

        IntPtr desktopDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(desktopDc);
            var bmi = new NativeMethods.BITMAPINFO
            {
                bmiHeader = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                    biSizeImage = (uint)needed
                }
            };

            dib = NativeMethods.CreateDIBSection(memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return false;

            oldObj = NativeMethods.SelectObject(memDc, dib);
            NativeMethods.BitBlt(
                memDc, 0, 0, width, height,
                desktopDc, physicalRect.X, physicalRect.Y,
                NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);

            Marshal.Copy(bitsPtr, buffer, 0, needed);
            return true;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                NativeMethods.SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero)
                NativeMethods.DeleteObject(dib);
            if (memDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memDc);
            if (desktopDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, desktopDc);
        }
    }

    public sealed class BlockInkSnapshot
    {
        public const int GridW = 16;
        public const int GridH = 6;
        public Rectangle InkRect { get; init; }
        public double OriginalEdgeEnergy { get; init; }
        public byte[] GridLuma { get; init; } = Array.Empty<byte>();
    }

    public enum BlockInkStatus
    {
        AllIntact,
        AnyChanged,
        AllVanished
    }

    /// <summary>
    /// Снимает микро-отпечаток (96 байт + контраст краёв) прямо по границам букв каждого переведённого блока.
    /// Позволяет за &lt;0.3 мс на кадр понять, исчез ли текст с экрана или изменился!
    /// </summary>
    public List<BlockInkSnapshot> CaptureBlockInkSnapshots(
        IReadOnlyList<ScreenTranslator.Models.TextOverlayBlock> blocks,
        byte[] bgra,
        int stride,
        int bmpW,
        int bmpH)
    {
        var list = new List<BlockInkSnapshot>(blocks.Count);
        foreach (var b in blocks)
        {
            var r = b.InkRect.Width >= 4 && b.InkRect.Height >= 4 ? b.InkRect : b.PixelRect;
            int x0 = Math.Clamp(r.X, 0, Math.Max(0, bmpW - 2));
            int y0 = Math.Clamp(r.Y, 0, Math.Max(0, bmpH - 2));
            int x1 = Math.Clamp(r.Right, x0 + 2, bmpW);
            int y1 = Math.Clamp(r.Bottom, y0 + 2, bmpH);
            var clamped = new Rectangle(x0, y0, x1 - x0, y1 - y0);

            var grid = SampleBlockLumaGrid(bgra, stride, clamped, out double edgeEnergy);
            list.Add(new BlockInkSnapshot
            {
                InkRect = clamped,
                OriginalEdgeEnergy = edgeEnergy,
                GridLuma = grid
            });
        }
        return list;
    }

    /// <summary>
    /// Мгновенная (&lt;0.3 мс) проверка всех отображаемых плашек: исчезли ли буквы или поменялся текст.
    /// </summary>
    public BlockInkStatus CheckBlocksInkState(
        IReadOnlyList<BlockInkSnapshot> snapshots,
        byte[] bgra,
        int stride,
        int bmpW,
        int bmpH)
    {
        if (snapshots.Count == 0) return BlockInkStatus.AllIntact;

        int vanishedCount = 0;
        int changedCount = 0;

        for (int i = 0; i < snapshots.Count; i++)
        {
            var snap = snapshots[i];
            if (snap.InkRect.Right > bmpW || snap.InkRect.Bottom > bmpH)
            {
                changedCount++;
                continue;
            }

            var currGrid = SampleBlockLumaGrid(bgra, stride, snap.InkRect, out double currEdge);
            long diffSum = 0;
            var orig = snap.GridLuma;
            for (int k = 0; k < orig.Length; k++)
                diffSum += Math.Abs(orig[k] - currGrid[k]);
            double meanDiff = (double)diffSum / orig.Length;

            // Если контраст букв рухнул до гладкого фона — текст физически исчез с экрана!
            bool vanished =
                (snap.OriginalEdgeEnergy >= 6.5 && currEdge < snap.OriginalEdgeEnergy * 0.34 && meanDiff >= 2.0) ||
                (snap.OriginalEdgeEnergy >= 7.5 && currEdge < 2.2 && meanDiff >= 1.5);

            if (vanished)
            {
                vanishedCount++;
                changedCount++;
                continue;
            }

            bool changed =
                meanDiff >= 4.2 ||
                (meanDiff >= 2.4 && Math.Abs(currEdge - snap.OriginalEdgeEnergy) >= Math.Max(3.0, snap.OriginalEdgeEnergy * 0.28));

            if (changed)
                changedCount++;
        }

        if (vanishedCount == snapshots.Count)
            return BlockInkStatus.AllVanished;
        if (changedCount > 0)
            return BlockInkStatus.AnyChanged;
        return BlockInkStatus.AllIntact;
    }

    private static byte[] SampleBlockLumaGrid(byte[] bgra, int stride, Rectangle r, out double edgeEnergy)
    {
        const int gw = BlockInkSnapshot.GridW;
        const int gh = BlockInkSnapshot.GridH;
        var grid = new byte[gw * gh];
        int idx = 0;

        for (int gy = 0; gy < gh; gy++)
        {
            int sy = r.Y + (int)((gy + 0.5) * r.Height / gh);
            int rowOff = sy * stride;
            for (int gx = 0; gx < gw; gx++)
            {
                int sx = r.X + (int)((gx + 0.5) * r.Width / gw);
                int p = rowOff + sx * 4;
                grid[idx++] = (byte)((bgra[p + 2] * 77 + bgra[p + 1] * 150 + bgra[p] * 29) >> 8);
            }
        }

        // Высокочастотная энергия букв внутри InkRect (с шагом 2px — сверхбыстро, точно отличает буквы от пустого фона)
        int stepX = Math.Max(1, r.Width / 48);
        int stepY = Math.Max(1, r.Height / 10);
        long edgeSum = 0;
        int samples = 0;

        for (int y = r.Y; y < r.Bottom; y += stepY)
        {
            int rowOff = y * stride;
            int prevLum = -1;
            for (int x = r.X; x < r.Right; x += stepX)
            {
                int p = rowOff + x * 4;
                int lum = (bgra[p + 2] * 77 + bgra[p + 1] * 150 + bgra[p] * 29) >> 8;
                if (prevLum >= 0)
                {
                    edgeSum += Math.Abs(lum - prevLum);
                    samples++;
                }
                prevLum = lum;
            }
        }

        edgeEnergy = samples > 0 ? (double)edgeSum / samples : 0.0;
        return grid;
    }

    /// <summary>
    /// Ультра-быстрый отпечаток кадра (48x16 в градациях серого) для проверки изменений без нагрузки на CPU (&lt;0.1 мс).
    /// </summary>
    public byte[] ComputeFingerprint(Bitmap bitmap)
    {
        var result = new byte[FingerWidth * FingerHeight];
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);

        try
        {
            int stride = data.Stride;
            int totalBytes = Math.Abs(stride) * bitmap.Height;
            var pixels = new byte[totalBytes];
            Marshal.Copy(data.Scan0, pixels, 0, totalBytes);

            int w = bitmap.Width;
            int h = bitmap.Height;
            int idx = 0;

            for (int fy = 0; fy < FingerHeight; fy++)
            {
                int sy = (int)((fy + 0.5) * h / FingerHeight);
                if (sy >= h) sy = h - 1;
                int rowOffset = sy * stride;

                for (int fx = 0; fx < FingerWidth; fx++)
                {
                    int sx = (int)((fx + 0.5) * w / FingerWidth);
                    if (sx >= w) sx = w - 1;
                    int p = rowOffset + sx * 4;
                    // Быстрая яркость (BGRA)
                    int b = pixels[p];
                    int g = pixels[p + 1];
                    int r = pixels[p + 2];
                    result[idx++] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return result;
    }

    public double ComputeMeanDiff(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 255.0;
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
            sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    /// <summary>
    /// Компактная вертикальная полоса кадра (32 колонки × полная высота по 1px) для мгновенного трекинга скролла (&lt;0.5 мс).
    /// Исключает крайний правый скроллбар, чтобы он не мешал точному совпадению строк.
    /// </summary>
    public sealed class VerticalStrip
    {
        public const int Cols = 32;
        public int Rows { get; init; }
        public int RowStep { get; init; }
        public int SourceHeight { get; init; }
        public byte[] Data { get; init; } = Array.Empty<byte>();
        public float[] RowEnergy { get; init; } = Array.Empty<float>();
    }

    public enum FrameChangeKind
    {
        Static,
        Scrolled,
        SceneChanged
    }

    public readonly record struct FrameChangeResult(
        FrameChangeKind Kind,
        int DyPixels,
        int BandTopPhys,
        int BandBottomPhys,
        double ZeroDiff,
        double MatchedDiff,
        double ChangedRowRatio);

    public VerticalStrip ComputeVerticalStrip(Bitmap bitmap)
    {
        int w = bitmap.Width;
        int h = bitmap.Height;
        var rect = new Rectangle(0, 0, w, h);
        var bmpData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int stride = bmpData.Stride;
            int totalBytes = Math.Abs(stride) * h;
            var pixels = new byte[totalBytes];
            Marshal.Copy(bmpData.Scan0, pixels, 0, totalBytes);
            return ComputeVerticalStripFromBgra(pixels, stride, w, h);
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }
    }

    public VerticalStrip ComputeVerticalStripFromBgra(byte[] pixels, int stride, int w, int h)
    {
        int rowStep = h > 1200 ? 2 : 1;
        int rows = Math.Max(1, h / rowStep);
        var data = new byte[rows * VerticalStrip.Cols];
        var energy = new float[rows];

        int xStart = (int)(w * 0.04);
        int xEnd = Math.Max(xStart + 1, (int)(w * 0.92));
        int spanW = xEnd - xStart;

        var colX = new int[VerticalStrip.Cols];
        for (int c = 0; c < VerticalStrip.Cols; c++)
            colX[c] = Math.Clamp(xStart + (int)((c + 0.5) * spanW / VerticalStrip.Cols), 0, w - 1);

        for (int r = 0; r < rows; r++)
        {
            int sy = Math.Min(h - 1, r * rowStep);
            int rowOff = sy * stride;
            int dstOff = r * VerticalStrip.Cols;
            int prevLum = 0;
            int rowEdgeSum = 0;

            for (int c = 0; c < VerticalStrip.Cols; c++)
            {
                int p = rowOff + colX[c] * 4;
                int lum = (pixels[p + 2] * 77 + pixels[p + 1] * 150 + pixels[p] * 29) >> 8;
                data[dstOff + c] = (byte)lum;
                if (c > 0) rowEdgeSum += Math.Abs(lum - prevLum);
                prevLum = lum;
            }
            energy[r] = rowEdgeSum / (float)(VerticalStrip.Cols - 1);
        }

        return new VerticalStrip
        {
            Rows = rows,
            RowStep = rowStep,
            SourceHeight = h,
            Data = data,
            RowEnergy = energy
        };
    }

    /// <summary>
    /// Определяет за &lt;0.6 мс, осталась ли картинка статичной, прокрутилась по вертикали на точное число пикселей dy,
    /// или сменилась целиком (новая страница/окно/субтитры).
    /// Знак dy: отрицательный = контент поехал ВВЕРХ (скролл вниз), положительный = контент поехал ВНИЗ (скролл вверх).
    /// </summary>
    public FrameChangeResult AnalyzeFrameChange(VerticalStrip prev, VerticalStrip curr)
    {
        if (prev.Rows != curr.Rows || prev.Rows < 24 || prev.RowStep != curr.RowStep)
            return new FrameChangeResult(FrameChangeKind.SceneChanged, 0, 0, curr.SourceHeight, 255, 255, 1.0);

        int rows = prev.Rows;
        const int cols = VerticalStrip.Cols;
        var a = prev.Data;
        var b = curr.Data;

        var rowDiffs = new float[rows];
        double totalDiffSum = 0;
        int changedRows = 0;
        double maxLocalBandDiff = 0;
        double winSum = 0;
        const int localWin = 6;

        for (int r = 0; r < rows; r++)
        {
            int off = r * cols;
            int sum = 0;
            for (int c = 0; c < cols; c++)
                sum += Math.Abs(a[off + c] - b[off + c]);
            float rd = sum / (float)cols;
            rowDiffs[r] = rd;
            totalDiffSum += rd;
            if (rd > 1.6f) changedRows++;

            winSum += rd;
            if (r >= localWin) winSum -= rowDiffs[r - localWin];
            if (r >= localWin - 1)
            {
                double localAvg = winSum / localWin;
                if (localAvg > maxLocalBandDiff) maxLocalBandDiff = localAvg;
            }
        }

        double zeroDiff = totalDiffSum / rows;
        double changedRatio = changedRows / (double)rows;

        // Почти ничего не изменилось (статика — но проверяем также локальную полосу, чтобы НЕ пропустить исчезновение 1 мелкой строки!)
        if (zeroDiff < 0.30 && maxLocalBandDiff < 2.8)
            return new FrameChangeResult(FrameChangeKind.Static, 0, 0, curr.SourceHeight, zeroDiff, zeroDiff, changedRatio);

        // Ищем активную полосу изменений (чтобы фиксированные шапка/подвал вроде Plugins и Settings не мешали скроллу!)
        int bandTop = -1;
        int bandBottom = -1;
        for (int r = 0; r < rows - 2; r++)
        {
            int hits = (rowDiffs[r] > 1.5f ? 1 : 0) + (rowDiffs[r + 1] > 1.5f ? 1 : 0) + (rowDiffs[r + 2] > 1.5f ? 1 : 0);
            if (hits >= 2) { bandTop = r; break; }
        }
        for (int r = rows - 1; r >= 2; r--)
        {
            int hits = (rowDiffs[r] > 1.5f ? 1 : 0) + (rowDiffs[r - 1] > 1.5f ? 1 : 0) + (rowDiffs[r - 2] > 1.5f ? 1 : 0);
            if (hits >= 2) { bandBottom = r; break; }
        }

        if (bandTop < 0 || bandBottom <= bandTop)
            return new FrameChangeResult(FrameChangeKind.Static, 0, 0, curr.SourceHeight, zeroDiff, zeroDiff, changedRatio);

        bandTop = Math.Max(0, bandTop - 6);
        bandBottom = Math.Min(rows - 1, bandBottom + 6);
        int bandH = bandBottom - bandTop + 1;

        // Если изменилась узкая полоска (например, 1 строка субтитров появилась/исчезла или сменилась):
        // не считаем скроллом, но при заметном локальном изменении (>= 2.8) обязательно сообщаем SceneChanged!
        if (changedRows < Math.Max(14, rows / 14) || bandH < 44)
        {
            bool scene = maxLocalBandDiff >= 2.8 || zeroDiff >= 2.0 || (changedRatio >= 0.20 && zeroDiff >= 1.0);
            return new FrameChangeResult(
                scene ? FrameChangeKind.SceneChanged : FrameChangeKind.Static,
                0, bandTop * curr.RowStep, bandBottom * curr.RowStep, zeroDiff, zeroDiff, changedRatio);
        }

        double bandZeroDiffSum = 0;
        for (int r = bandTop; r <= bandBottom; r++) bandZeroDiffSum += rowDiffs[r];
        double bandZeroDiff = bandZeroDiffSum / bandH;

        int maxShift = Math.Min(bandH * 48 / 100, 340 / curr.RowStep);
        if (maxShift < 4)
            return new FrameChangeResult(FrameChangeKind.SceneChanged, 0, bandTop * curr.RowStep, bandBottom * curr.RowStep, zeroDiff, zeroDiff, changedRatio);

        // 1. Грубый поиск лучшего вертикального сдвига dy (шаг 6 строк, каждая 2-я строка и 2-я колонка -> ~0.15 мс)
        int bestCoarse1 = 0, bestCoarse2 = 0;
        double score1 = double.MaxValue, score2 = double.MaxValue;

        for (int dy = -maxShift; dy <= maxShift; dy += 6)
        {
            if (dy == 0) continue;
            double s = EvalShiftDiff(a, b, bandTop, bandBottom, dy, rowStep: 2, colStep: 2);
            if (s < score1)
            {
                score2 = score1; bestCoarse2 = bestCoarse1;
                score1 = s; bestCoarse1 = dy;
            }
            else if (s < score2)
            {
                score2 = s; bestCoarse2 = dy;
            }
        }

        // 2. Точный попиксельный поиск вокруг 2 лучших кандидатов (±6 строк)
        int bestDy = 0;
        double bestDiff = double.MaxValue;
        var candidates = new[] { bestCoarse1, bestCoarse2 };
        foreach (int center in candidates)
        {
            if (center == 0) continue;
            int lo = Math.Max(-maxShift, center - 6);
            int hi = Math.Min(maxShift, center + 6);
            for (int dy = lo; dy <= hi; dy++)
            {
                if (dy == 0) continue;
                double s = EvalShiftDiff(a, b, bandTop, bandBottom, dy, rowStep: 1, colStep: 1);
                if (s < bestDiff)
                {
                    bestDiff = s;
                    bestDy = dy;
                }
            }
        }

        // Проверяем, что в перекрытии реально есть текст/детали (не пустой однотонный фон)
        double overlapEnergy = 0;
        int ovStart = Math.Max(bandTop, bandTop - bestDy);
        int ovEnd = Math.Min(bandBottom, bandBottom - bestDy);
        int ovCount = Math.Max(1, ovEnd - ovStart + 1);
        for (int r = ovStart; r <= ovEnd; r++)
            overlapEnergy += prev.RowEnergy[r];
        overlapEnergy /= ovCount;

        bool isRealScroll =
            Math.Abs(bestDy) >= 2 &&
            overlapEnergy >= 0.85 &&
            bestDiff < bandZeroDiff * 0.54 &&
            bestDiff < 5.2;

        if (isRealScroll)
        {
            return new FrameChangeResult(
                FrameChangeKind.Scrolled,
                bestDy * curr.RowStep,
                bandTop * curr.RowStep,
                bandBottom * curr.RowStep,
                bandZeroDiff,
                bestDiff,
                changedRatio);
        }

        // Не вертикальный скролл: решаем, это реальная смена сцены или мелкое дрожание/курсор
        bool isSceneChanged = zeroDiff >= 1.5 || (changedRatio >= 0.22 && zeroDiff >= 0.85);
        return new FrameChangeResult(
            isSceneChanged ? FrameChangeKind.SceneChanged : FrameChangeKind.Static,
            0,
            bandTop * curr.RowStep,
            bandBottom * curr.RowStep,
            zeroDiff,
            bestDiff,
            changedRatio);
    }

    private static double EvalShiftDiff(byte[] prev, byte[] curr, int bandTop, int bandBottom, int dy, int rowStep, int colStep)
    {
        int rStart = Math.Max(bandTop, bandTop - dy);
        int rEnd = Math.Min(bandBottom, bandBottom - dy);
        if (rEnd - rStart < 20) return double.MaxValue;

        const int cols = VerticalStrip.Cols;
        long sum = 0;
        int samples = 0;

        for (int r = rStart; r <= rEnd; r += rowStep)
        {
            int offPrev = r * cols;
            int offCurr = (r + dy) * cols;
            for (int c = 0; c < cols; c += colStep)
            {
                sum += Math.Abs(prev[offPrev + c] - curr[offCurr + c]);
                samples++;
            }
        }

        return samples > 0 ? (double)sum / samples : double.MaxValue;
    }

    /// <summary>
    /// Сжимает вырезанный скриншот в лёгкий JPEG (уменьшая только слишком большие области) для быстрой отправки в Gemini Vision.
    /// </summary>
    public byte[] EncodeJpeg(Bitmap source, int maxDimension = 1280, long quality = 82L)
    {
        Bitmap target = source;
        bool disposeTarget = false;

        if (source.Width > maxDimension || source.Height > maxDimension)
        {
            double scale = Math.Min((double)maxDimension / source.Width, (double)maxDimension / source.Height);
            int nw = Math.Max(1, (int)Math.Round(source.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(source.Height * scale));
            target = new Bitmap(nw, nh, PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(target);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.DrawImage(source, 0, 0, nw, nh);
            disposeTarget = true;
        }

        try
        {
            using var ms = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec is not null)
            {
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
                target.Save(ms, codec, ep);
            }
            else
            {
                target.Save(ms, ImageFormat.Jpeg);
            }
            return ms.ToArray();
        }
        finally
        {
            if (disposeTarget)
                target.Dispose();
        }
    }
}
