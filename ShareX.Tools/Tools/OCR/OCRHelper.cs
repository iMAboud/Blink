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
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.Tools;

public static class OCRHelper
{
    public static Task<OCRResult> Recognize(Bitmap bitmap)
    {
        return Task.Run(() => PaddleOCREngine.Shared.Recognize(bitmap));
    }

    public static async Task<string> OCR(Bitmap bitmap, bool singleLine = false, bool separateParagraphs = true)
    {
        OCRResult result = await Recognize(bitmap);
        return result.GetText(singleLine, separateParagraphs);
    }
}
