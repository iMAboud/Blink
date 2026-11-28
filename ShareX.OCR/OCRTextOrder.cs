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

using System.Text;

namespace ShareX.OCR;

// Helpers for script detection and converting visual left-to-right OCR output into logical RTL/LTR order.
public static class OCRTextOrder
{
    private enum Direction
    {
        Neutral,
        Ltr,
        Rtl
    }

    public static bool IsRtlChar(char c) =>
        (c >= '\u0590' && c <= '\u08FF') ||
        (c >= '\uFB1D' && c <= '\uFDFF') ||
        (c >= '\uFE70' && c <= '\uFEFF');

    public static bool ContainsRtlChar(string text)
    {
        foreach (char c in text)
        {
            if (IsRtlChar(c))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsCjkChar(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3040' && c <= '\u30FF') ||
        (c >= '\u3400' && c <= '\u4DBF');

    // Scripts not covered by PP-OCRv6_small_rec (which supports CJK, Japanese, English, Greek, and Latin).
    public static bool IsNonLatinNonCjkChar(char c) =>
        IsRtlChar(c) ||
        (c >= '\u0400' && c <= '\u052F') || // Cyrillic
        (c >= '\u0530' && c <= '\u058F') || // Armenian
        (c >= '\u0900' && c <= '\u0DFF') || // Indic / Sinhala
        (c >= '\u0E00' && c <= '\u109F') || // Thai / Lao / Tibetan / Myanmar
        (c >= '\u10A0' && c <= '\u10FF') || // Georgian
        (c >= '\u1100' && c <= '\u11FF') || // Hangul Jamo
        (c >= '\u1200' && c <= '\u137F') || // Ethiopic
        (c >= '\u1780' && c <= '\u17FF') || // Khmer
        (c >= '\u3130' && c <= '\u318F') || // Hangul Compatibility Jamo
        (c >= '\uAC00' && c <= '\uD7AF');   // Hangul Syllables

    public static int CountNonLatinNonCjkChars(string text)
    {
        int count = 0;

        foreach (char c in text)
        {
            if (IsNonLatinNonCjkChar(c))
            {
                count++;
            }
        }

        return count;
    }

    public static int CountAsciiAlnum(string text)
    {
        int count = 0;

        foreach (char c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                count++;
            }
        }

        return count;
    }

    // Detects OCR corruption where an ASCII letter directly touches a non-Latin letter inside the same token.
    public static bool HasMixedScriptWord(string text)
    {
        bool hasAsciiLetter = false;
        bool hasNonLatin = false;

        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                if (hasAsciiLetter && hasNonLatin)
                {
                    return true;
                }

                hasAsciiLetter = false;
                hasNonLatin = false;
            }
            else if (char.IsAsciiLetter(c))
            {
                hasAsciiLetter = true;
            }
            else if (IsNonLatinNonCjkChar(c))
            {
                hasNonLatin = true;
            }
        }

        return hasAsciiLetter && hasNonLatin;
    }

    public static bool IsLtrStrong(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z') ||
        (c >= '\u00C0' && c <= '\u024F') ||
        (c >= '\u0370' && c <= '\u03FF') ||
        IsCjkChar(c);

    private static Direction GetTextDirection(string text)
    {
        bool hasRtl = false;
        bool hasLtr = false;

        foreach (char c in text)
        {
            if (IsRtlChar(c))
            {
                hasRtl = true;
            }
            else if (IsLtrStrong(c))
            {
                hasLtr = true;
            }
        }

        if (hasRtl && !hasLtr)
        {
            return Direction.Rtl;
        }

        if (hasLtr && !hasRtl)
        {
            return Direction.Ltr;
        }

        return hasRtl ? Direction.Rtl : Direction.Neutral;
    }

    // Converts visual left-to-right text (from CTC recognition of an RTL/mixed line) into logical reading order.
    public static string ReorderVisualRtlLine(string text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsRtlChar(text))
        {
            return text;
        }

        (Direction first, Direction last) = GetEdgeStrongDirections(text);

        if (first == Direction.Ltr && last == Direction.Ltr)
        {
            return ReverseRtlCharacterRuns(text);
        }

        // Tokenize into LTR runs (letters/digits), RTL chars, and neutrals; merge LTR+Neutral+LTR spans so multi-word
        // English/number phrases like "Network & Internet" or "Windows 11 Pro" stay left-to-right when reversed.
        List<(Direction Dir, string Value)> tokens = [];
        int i = 0;

        while (i < text.Length)
        {
            char c = text[i];

            if (IsRtlChar(c))
            {
                int start = i;
                while (i < text.Length && IsRtlChar(text[i]))
                {
                    i++;
                }

                char[] rtlChars = text[start..i].ToCharArray();
                Array.Reverse(rtlChars);
                tokens.Add((Direction.Rtl, new string(rtlChars)));
            }
            else if (IsLtrStrong(c) || char.IsAsciiDigit(c))
            {
                int start = i;
                while (i < text.Length && (IsLtrStrong(text[i]) || char.IsAsciiDigit(text[i])))
                {
                    i++;
                }

                tokens.Add((Direction.Ltr, text[start..i]));
            }
            else
            {
                int start = i;
                while (i < text.Length && !IsRtlChar(text[i]) && !IsLtrStrong(text[i]) && !char.IsAsciiDigit(text[i]))
                {
                    i++;
                }

                tokens.Add((Direction.Neutral, text[start..i]));
            }
        }

        List<(Direction Dir, string Value)> merged = MergeLtrSpans(tokens, spaceSeparated: false);
        StringBuilder sb = new(text.Length);

        for (int k = merged.Count - 1; k >= 0; k--)
        {
            sb.Append(merged[k].Value);
        }

        return sb.ToString();
    }

    // Converts visually left-to-right ordered words (where each word already has logical characters, e.g. from Windows OCR)
    // into logical RTL/LTR word order.
    public static string OrderVisualRtlWords(IReadOnlyList<string> visualWords)
    {
        if (visualWords.Count == 0)
        {
            return string.Empty;
        }

        if (!visualWords.Any(ContainsRtlChar))
        {
            return string.Join(" ", visualWords);
        }

        Direction first = Direction.Neutral;
        Direction last = Direction.Neutral;

        foreach (string word in visualWords)
        {
            Direction dir = GetStrongWordDirection(word);
            if (dir != Direction.Neutral)
            {
                if (first == Direction.Neutral)
                {
                    first = dir;
                }

                last = dir;
            }
        }

        if (first == Direction.Ltr && last == Direction.Ltr)
        {
            return string.Join(" ", ReverseRtlWordRuns(visualWords));
        }

        List<(Direction Dir, string Value)> tokens = [];

        foreach (string word in visualWords)
        {
            Direction dir = ContainsRtlChar(word)
                ? Direction.Rtl
                : (word.Any(c => IsLtrStrong(c) || char.IsAsciiDigit(c)) ? Direction.Ltr : Direction.Neutral);
            tokens.Add((dir, word));
        }

        List<(Direction Dir, string Value)> merged = MergeLtrSpans(tokens, spaceSeparated: true);
        List<string> ordered = new(merged.Count);

        for (int k = merged.Count - 1; k >= 0; k--)
        {
            ordered.Add(merged[k].Value);
        }

        return string.Join(" ", ordered);
    }

    public static bool IsRtlLine(IReadOnlyList<string> visualLeftToRightSegments)
    {
        if (!visualLeftToRightSegments.Any(ContainsRtlChar))
        {
            return false;
        }

        Direction first = Direction.Neutral;
        Direction last = Direction.Neutral;

        foreach (string seg in visualLeftToRightSegments)
        {
            Direction dir = GetTextDirection(seg);
            if (dir != Direction.Neutral)
            {
                if (first == Direction.Neutral)
                {
                    first = dir;
                }

                last = dir;
            }
        }

        return !(first == Direction.Ltr && last == Direction.Ltr);
    }

    private static (Direction First, Direction Last) GetEdgeStrongDirections(string text)
    {
        Direction first = Direction.Neutral;
        Direction last = Direction.Neutral;

        foreach (char c in text)
        {
            Direction dir = IsRtlChar(c) ? Direction.Rtl : (IsLtrStrong(c) ? Direction.Ltr : Direction.Neutral);
            if (dir != Direction.Neutral)
            {
                if (first == Direction.Neutral)
                {
                    first = dir;
                }

                last = dir;
            }
        }

        return (first, last);
    }

    private static Direction GetStrongWordDirection(string word)
    {
        if (ContainsRtlChar(word))
        {
            return Direction.Rtl;
        }

        return word.Any(IsLtrStrong) ? Direction.Ltr : Direction.Neutral;
    }

    private static string ReverseRtlCharacterRuns(string text)
    {
        StringBuilder sb = new(text.Length);
        int i = 0;

        while (i < text.Length)
        {
            if (!IsRtlChar(text[i]))
            {
                sb.Append(text[i]);
                i++;
                continue;
            }

            int start = i;
            int end = i;

            while (i < text.Length)
            {
                if (IsRtlChar(text[i]))
                {
                    end = i + 1;
                    i++;
                }
                else if (text[i] == ' ')
                {
                    int look = i + 1;
                    while (look < text.Length && text[look] == ' ')
                    {
                        look++;
                    }

                    if (look < text.Length && IsRtlChar(text[look]))
                    {
                        i = look;
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            for (int k = end - 1; k >= start; k--)
            {
                sb.Append(text[k]);
            }

            i = end;
        }

        return sb.ToString();
    }

    private static List<string> ReverseRtlWordRuns(IReadOnlyList<string> words)
    {
        List<string> result = new(words.Count);
        int i = 0;

        while (i < words.Count)
        {
            if (!ContainsRtlChar(words[i]))
            {
                result.Add(words[i]);
                i++;
                continue;
            }

            int start = i;
            while (i < words.Count && ContainsRtlChar(words[i]))
            {
                i++;
            }

            for (int k = i - 1; k >= start; k--)
            {
                result.Add(words[k]);
            }
        }

        return result;
    }

    private static List<(Direction Dir, string Value)> MergeLtrSpans(List<(Direction Dir, string Value)> tokens, bool spaceSeparated)
    {
        List<(Direction Dir, string Value)> merged = new(tokens.Count);
        int i = 0;

        while (i < tokens.Count)
        {
            if (tokens[i].Dir != Direction.Ltr)
            {
                merged.Add(tokens[i]);
                i++;
                continue;
            }

            StringBuilder ltr = new(tokens[i].Value);
            int lastLtrIndex = i;
            int j = i + 1;

            while (j < tokens.Count && tokens[j].Dir != Direction.Rtl)
            {
                if (tokens[j].Dir == Direction.Ltr)
                {
                    for (int k = lastLtrIndex + 1; k <= j; k++)
                    {
                        if (spaceSeparated)
                        {
                            ltr.Append(' ');
                        }

                        ltr.Append(tokens[k].Value);
                    }

                    lastLtrIndex = j;
                }

                j++;
            }

            merged.Add((Direction.Ltr, ltr.ToString()));
            i = lastLtrIndex + 1;
        }

        return merged;
    }
}
