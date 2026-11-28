#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.
*/

#endregion License Information (GPL v3)

using ShareX.OCR;
using SkiaSharp;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.Tools;

public static class OCRHelper
{
    private static readonly HashSet<string> PaddleCoveredScripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Latn", "Hans", "Hant", "Jpan", "Kana", "Hira", "Hrkt", "Grek"
    };

    private sealed record WinOcrLineCandidate(
        SKRect Bounds,
        string Text,
        int NonLatinCount,
        int AsciiAlnumCount,
        bool HasMixedScriptWord);

    public static async Task<OCRResult> Recognize(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new OCRResult([]);
        }

        Language[] nonLatinLanguages = GetSupplementWindowsLanguages();
        if (nonLatinLanguages.Length == 0)
        {
            return await Task.Run(() => PaddleOCREngine.Shared.Recognize(bitmap));
        }

        Task<OCRResult> paddleTask = Task.Run(() => PaddleOCREngine.Shared.Recognize(bitmap));
        Task<List<WinOcrLineCandidate>> winTask = RecognizeWindowsAsync(bitmap, nonLatinLanguages);

        await Task.WhenAll(paddleTask, winTask);

        OCRResult paddleResult = await paddleTask;
        List<WinOcrLineCandidate> winLines = await winTask;

        return winLines.Count == 0 ? paddleResult : MergeResults(paddleResult, winLines);
    }

    public static async Task<string> OCR(Bitmap bitmap, bool singleLine = false, bool separateParagraphs = true)
    {
        OCRResult result = await Recognize(bitmap);
        return result.GetText(singleLine, separateParagraphs);
    }

    private static Language[] GetSupplementWindowsLanguages()
    {
        try
        {
            List<Language> selected = [];
            HashSet<string> seenScripts = new(StringComparer.OrdinalIgnoreCase);

            foreach (Language language in OcrEngine.AvailableRecognizerLanguages)
            {
                if (!PaddleCoveredScripts.Contains(language.Script) && seenScripts.Add(language.Script))
                {
                    selected.Add(language);
                }
            }

            return [.. selected];
        }
        catch
        {
            return [];
        }
    }

    private static async Task<List<WinOcrLineCandidate>> RecognizeWindowsAsync(Bitmap bitmap, Language[] languages)
    {
        List<WinOcrLineCandidate> lines = [];

        try
        {
            float scale = Math.Max(bitmap.Width, bitmap.Height) * 2L <= OcrEngine.MaxImageDimension ? 2f : 1f;
            using SoftwareBitmap softwareBitmap = CreateSoftwareBitmap(bitmap, scale);

            foreach (Language language in languages)
            {
                OcrEngine? engine = OcrEngine.TryCreateFromLanguage(language);
                if (engine == null)
                {
                    continue;
                }

                OcrResult result = await engine.RecognizeAsync(softwareBitmap);
                bool isRtlLanguage = language.LayoutDirection == LanguageLayoutDirection.Rtl;

                foreach (OcrLine line in result.Lines)
                {
                    WinOcrLineCandidate? candidate = BuildWinOcrLine(line, isRtlLanguage, scale);
                    if (candidate != null)
                    {
                        lines.Add(candidate);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(OCRHelper), "Windows OCR supplement failed.", ex);
        }

        return DeduplicateWinLines(lines);
    }

    private static SoftwareBitmap CreateSoftwareBitmap(Bitmap bitmap, float scale)
    {
        int targetWidth = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
        int targetHeight = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
        SKImageInfo info = new(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);

        using Bitmap prepared = new(info);
        using (SKCanvas canvas = new(prepared))
        {
            canvas.Clear(SKColors.White);
            using SKImage image = SKImage.FromBitmap(bitmap);
            SKSamplingOptions sampling = scale > 1f
                ? new SKSamplingOptions(SKCubicResampler.CatmullRom)
                : new SKSamplingOptions(SKFilterMode.Linear);
            canvas.DrawImage(image, SKRect.Create(targetWidth, targetHeight), sampling);
        }

        byte[] bytes = prepared.GetPixelSpan().ToArray();
        return SoftwareBitmap.CreateCopyFromBuffer(
            bytes.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            targetWidth,
            targetHeight,
            BitmapAlphaMode.Premultiplied);
    }

    private static WinOcrLineCandidate? BuildWinOcrLine(OcrLine line, bool isRtlLanguage, float scale)
    {
        if (line.Words.Count == 0)
        {
            return null;
        }

        List<OcrWord> visualWords = [.. line.Words.OrderBy(word => word.BoundingRect.X)];
        string[] wordTexts = [.. visualWords.Select(word => word.Text)];
        string orderedText = isRtlLanguage
            ? OCRTextOrder.OrderVisualRtlWords(wordTexts)
            : string.Join(" ", wordTexts);

        int nonLatinCount = OCRTextOrder.CountNonLatinNonCjkChars(orderedText);
        if (nonLatinCount == 0)
        {
            return null;
        }

        float left = float.MaxValue;
        float top = float.MaxValue;
        float right = float.MinValue;
        float bottom = float.MinValue;

        foreach (OcrWord word in visualWords)
        {
            Windows.Foundation.Rect r = word.BoundingRect;
            left = Math.Min(left, (float)(r.X / scale));
            top = Math.Min(top, (float)(r.Y / scale));
            right = Math.Max(right, (float)((r.X + r.Width) / scale));
            bottom = Math.Max(bottom, (float)((r.Y + r.Height) / scale));
        }

        SKRect bounds = new(left, top, right, bottom);
        return new WinOcrLineCandidate(
            bounds,
            orderedText,
            nonLatinCount,
            OCRTextOrder.CountAsciiAlnum(orderedText),
            OCRTextOrder.HasMixedScriptWord(orderedText));
    }

    private static List<WinOcrLineCandidate> DeduplicateWinLines(List<WinOcrLineCandidate> lines)
    {
        if (lines.Count <= 1)
        {
            return lines;
        }

        List<WinOcrLineCandidate> result = [];

        foreach (WinOcrLineCandidate candidate in lines)
        {
            int existingIndex = result.FindIndex(existing => OverlapsSameLine(existing.Bounds, candidate.Bounds));
            if (existingIndex < 0)
            {
                result.Add(candidate);
                continue;
            }

            WinOcrLineCandidate existing = result[existingIndex];
            if (IsBetterWinCandidate(candidate, existing))
            {
                result[existingIndex] = candidate;
            }
        }

        return result;
    }

    private static bool IsBetterWinCandidate(WinOcrLineCandidate candidate, WinOcrLineCandidate existing)
    {
        if (candidate.HasMixedScriptWord != existing.HasMixedScriptWord)
        {
            return !candidate.HasMixedScriptWord;
        }

        int candidateScore = candidate.NonLatinCount + candidate.AsciiAlnumCount;
        int existingScore = existing.NonLatinCount + existing.AsciiAlnumCount;
        return candidateScore > existingScore;
    }

    private static OCRResult MergeResults(OCRResult paddleResult, List<WinOcrLineCandidate> winLines)
    {
        List<OCRTextRegion> regions = [.. paddleResult.Regions];

        foreach (WinOcrLineCandidate winLine in winLines)
        {
            List<int> overlappingIndices = [];
            for (int i = 0; i < regions.Count; i++)
            {
                if (OverlapsSameLine(regions[i].Bounds, winLine.Bounds))
                {
                    overlappingIndices.Add(i);
                }
            }

            if (overlappingIndices.Count == 0)
            {
                regions.Add(CreateRegion(winLine));
                continue;
            }

            List<OCRTextRegion> overlapping = [.. overlappingIndices.Select(i => regions[i])];
            if (!ShouldPreferWinLine(overlapping, winLine))
            {
                continue;
            }

            for (int i = overlappingIndices.Count - 1; i >= 0; i--)
            {
                regions.RemoveAt(overlappingIndices[i]);
            }

            regions.Add(CreateRegion(winLine));
        }

        return new OCRResult(regions);
    }

    private static bool ShouldPreferWinLine(List<OCRTextRegion> overlapping, WinOcrLineCandidate winLine)
    {
        string combinedPaddle = string.Join(" ", overlapping.Select(r => r.Text));
        int paddleNonLatin = OCRTextOrder.CountNonLatinNonCjkChars(combinedPaddle);
        int paddleAlnum = OCRTextOrder.CountAsciiAlnum(combinedPaddle);
        bool paddleCorrupt = overlapping.Any(r => OCRTextOrder.HasMixedScriptWord(r.Text));
        float paddleMinScore = overlapping.Min(r => r.Score);

        if (paddleNonLatin == 0)
        {
            return winLine.NonLatinCount >= 2 ||
                (winLine.NonLatinCount >= 1 && (paddleMinScore < 0.85f || combinedPaddle.Trim().Length <= 2));
        }

        if (paddleCorrupt && !winLine.HasMixedScriptWord)
        {
            return true;
        }

        if (winLine.AsciiAlnumCount >= paddleAlnum + 2 && !winLine.HasMixedScriptWord)
        {
            return true;
        }

        return winLine.NonLatinCount >= paddleNonLatin + 3 &&
            winLine.AsciiAlnumCount >= paddleAlnum &&
            !winLine.HasMixedScriptWord;
    }

    private static bool OverlapsSameLine(SKRect a, SKRect b)
    {
        float minHeight = Math.Min(a.Height, b.Height);
        float maxHeight = Math.Max(a.Height, b.Height);
        if (minHeight <= 0 || maxHeight > minHeight * 2.2f)
        {
            return false;
        }

        float verticalOverlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        float horizontalOverlap = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        return verticalOverlap >= minHeight * 0.45f && horizontalOverlap > 0;
    }

    private static OCRTextRegion CreateRegion(WinOcrLineCandidate line)
    {
        SKRect r = line.Bounds;
        SKPoint[] points =
        [
            new SKPoint(r.Left, r.Top),
            new SKPoint(r.Right, r.Top),
            new SKPoint(r.Right, r.Bottom),
            new SKPoint(r.Left, r.Bottom)
        ];
        return new OCRTextRegion(points, line.Text, 0.9f);
    }
}
