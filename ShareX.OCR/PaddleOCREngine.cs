#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace ShareX.OCR;

// Offline OCR with the PaddleOCR PP-OCRv6 models: a detection model finds the text lines and a recognition model
// reads each one. The models are multilingual, so there is no language to choose.
public sealed class PaddleOCREngine : IDisposable
{
    // Models in the order they are preferred, the biggest and most accurate first. The small models ship with ShareX;
    // a user who downloads the medium models into the models folder gets them instead. The tiny models are used only
    // when the small ones have been removed. Detection and recognition are picked separately, so either one can be
    // replaced on its own.
    private static readonly string[] DetectionModelNames = ["PP-OCRv6_medium_det", "PP-OCRv6_small_det", "PP-OCRv6_tiny_det"];
    private static readonly string[] RecognitionModelNames = ["PP-OCRv6_medium_rec", "PP-OCRv6_small_rec", "PP-OCRv6_tiny_rec"];
    private const string BuiltInDetectionModelName = "PP-OCRv6_small_det";
    private const string BuiltInRecognitionModelName = "PP-OCRv6_small_rec";

    // Hugging Face names the ONNX downloads with this suffix, so a folder copied from there as-is is found too.
    private const string DownloadFolderSuffix = "_onnx";

    // Recognized text below this confidence is usually an icon or noise read as characters.
    public const float DefaultMinScore = 0.5f;

    private static readonly Lock SharedLock = new();
    private static PaddleOCREngine? _shared;

    private readonly TextDetector _detector;
    private readonly TextRecognizer _recognizer;
    private readonly List<string> _companionRecognitionFolders;
    private readonly Lock _companionLock = new();
    private List<TextRecognizer>? _companionRecognizers;
    private bool _disposed;

    // The folders of the models in use.
    public string DetectionModelFolder { get; }
    public string RecognitionModelFolder { get; }

    // The models are copied next to the application under this folder.
    public static string DefaultModelsFolder => Path.Combine(AppContext.BaseDirectory, "Models");
    public static string? AdditionalModelsFolder { get; set; }

    // Loading the models takes a moment, so one engine is kept for the life of the process.
    public static PaddleOCREngine Shared
    {
        get
        {
            lock (SharedLock)
            {
                return _shared ??= new PaddleOCREngine(DefaultModelsFolder, AdditionalModelsFolder);
            }
        }
    }

    public PaddleOCREngine(string modelsFolder)
        : this(modelsFolder, [])
    {
    }

    public PaddleOCREngine(string modelsFolder, params string?[] additionalModelsFolders)
    {
        using SessionOptions sessionOptions = CreateSessionOptions();

        DetectionModelFolder = FindModelFolder(modelsFolder, DetectionModelNames, BuiltInDetectionModelName, additionalModelsFolders);
        RecognitionModelFolder = FindModelFolder(modelsFolder, RecognitionModelNames, BuiltInRecognitionModelName, additionalModelsFolders);
        _companionRecognitionFolders = FindCompanionRecognitionFolders(modelsFolder, RecognitionModelFolder, additionalModelsFolders);
        _detector = new TextDetector(DetectionModelFolder, sessionOptions);

        try
        {
            _recognizer = new TextRecognizer(RecognitionModelFolder, sessionOptions);
        }
        catch
        {
            _detector.Dispose();
            throw;
        }
    }

    private static SessionOptions CreateSessionOptions() => new()
    {
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
    };

    // Returns the first model in the list that has both its files. When none does, the built-in one is returned, so
    // loading it reports that model as missing.
    private static string FindModelFolder(string modelsFolder, string[] modelNames, string builtInModelName, params string?[] additionalModelsFolders)
    {
        foreach (string folderRoot in EnumerateModelRoots(modelsFolder, additionalModelsFolders))
        {
            foreach (string modelName in modelNames)
            {
                foreach (string folderName in (string[])[modelName, modelName + DownloadFolderSuffix])
                {
                    string folder = Path.Combine(folderRoot, folderName);

                    if (HasModelFiles(folder))
                    {
                        return folder;
                    }
                }
            }
        }

        return Path.Combine(modelsFolder, builtInModelName);
    }

    private static List<string> FindCompanionRecognitionFolders(string modelsFolder, string primaryRecognitionFolder, params string?[] additionalModelsFolders)
    {
        string primaryFullPath = Path.GetFullPath(primaryRecognitionFolder);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase) { primaryFullPath };
        List<string> companions = [];

        foreach (string root in EnumerateModelRoots(modelsFolder, additionalModelsFolders))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(dir);
                if (!name.Contains("_rec", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Do not load lower-tier PP-OCRv6 models as companions to the chosen PP-OCRv6 model.
                if (DetectionModelNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    RecognitionModelNames.Any(m => name.Equals(m, StringComparison.OrdinalIgnoreCase) || name.Equals(m + DownloadFolderSuffix, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string full = Path.GetFullPath(dir);
                if (seen.Add(full) && HasModelFiles(dir))
                {
                    companions.Add(dir);
                }
            }
        }

        return companions;
    }

    private static IEnumerable<string> EnumerateModelRoots(string primaryRoot, params string?[] additionalRoots)
    {
        if (additionalRoots != null)
        {
            foreach (string? extra in additionalRoots)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    yield return extra;
                }
            }
        }

        yield return primaryRoot;
    }

    private static bool HasModelFiles(string folder) =>
        File.Exists(Path.Combine(folder, "inference.onnx")) && File.Exists(Path.Combine(folder, "inference.yml"));

    private List<TextRecognizer> GetCompanionRecognizers()
    {
        lock (_companionLock)
        {
            if (_companionRecognizers != null)
            {
                return _companionRecognizers;
            }

            List<TextRecognizer> list = [];
            using SessionOptions sessionOptions = CreateSessionOptions();

            foreach (string folder in _companionRecognitionFolders)
            {
                try
                {
                    list.Add(new TextRecognizer(folder, sessionOptions));
                }
                catch
                {
                }
            }

            _companionRecognizers = list;
            return list;
        }
    }

    public OCRResult Recognize(SKBitmap bitmap, float minScore = DefaultMinScore)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new OCRResult([]);
        }

        using SKBitmap source = ImageTensor.ToOpaqueBgra(bitmap);
        using SKImage image = SKImage.FromBitmap(source);
        List<SKPoint[]> boxes = _detector.Detect(image);

        if (boxes.Count == 0)
        {
            return new OCRResult([]);
        }

        (string Text, float Score)[] texts = _recognizer.Recognize(image, boxes);

        if (_companionRecognitionFolders.Count > 0)
        {
            List<int> candidateIndices = [];
            for (int i = 0; i < boxes.Count; i++)
            {
                if (ShouldTryCompanion(boxes[i], texts[i]))
                {
                    candidateIndices.Add(i);
                }
            }

            if (candidateIndices.Count > 0)
            {
                List<SKPoint[]> candidateBoxes = [.. candidateIndices.Select(idx => boxes[idx])];

                foreach (TextRecognizer companion in GetCompanionRecognizers())
                {
                    (string Text, float Score)[] companionTexts = companion.Recognize(image, candidateBoxes);

                    for (int j = 0; j < candidateIndices.Count; j++)
                    {
                        int idx = candidateIndices[j];
                        if (ShouldPreferCompanion(texts[idx], companionTexts[j], minScore))
                        {
                            texts[idx] = companionTexts[j];
                        }
                    }
                }
            }
        }

        List<OCRTextRegion> regions = [];

        for (int i = 0; i < boxes.Count; i++)
        {
            string text = texts[i].Text.Trim();

            if (text.Length > 0 && texts[i].Score >= minScore)
            {
                regions.Add(new OCRTextRegion(boxes[i], text, texts[i].Score));
            }
        }

        return new OCRResult(regions);
    }

    private static bool ShouldTryCompanion(SKPoint[] box, (string Text, float Score) primary)
    {
        string trimmed = primary.Text.Trim();
        if (trimmed.Length == 0 || primary.Score < 0.96f || trimmed.Contains("  ", StringComparison.Ordinal))
        {
            return true;
        }

        float width = Math.Max(SKPoint.Distance(box[0], box[1]), SKPoint.Distance(box[3], box[2]));
        float height = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
        return height > 0 && (width / height) > trimmed.Length * 1.1f;
    }

    private static bool ShouldPreferCompanion((string Text, float Score) primary, (string Text, float Score) companion, float minScore)
    {
        string companionTrimmed = companion.Text.Trim();
        if (companionTrimmed.Length == 0 || companion.Score < minScore)
        {
            return false;
        }

        int companionNonLatin = OCRTextOrder.CountNonLatinNonCjkChars(companionTrimmed);
        int primaryNonLatin = OCRTextOrder.CountNonLatinNonCjkChars(primary.Text);

        if (companionNonLatin > primaryNonLatin)
        {
            return companionNonLatin >= 2 || primary.Score < 0.8f || string.IsNullOrWhiteSpace(primary.Text);
        }

        return string.IsNullOrWhiteSpace(primary.Text) && companion.Score >= minScore;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _detector.Dispose();
        _recognizer.Dispose();

        if (_companionRecognizers != null)
        {
            foreach (TextRecognizer companion in _companionRecognizers)
            {
                companion.Dispose();
            }
        }
    }
}
