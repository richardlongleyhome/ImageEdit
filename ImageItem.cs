using System.Drawing;
using System.Drawing.Imaging;

namespace ImageEdit;

/// <summary>
/// One picture in the carousel: its decoded pixels plus any unsaved edits.
/// </summary>
/// <remarks>
/// Rotation, flip, crop, straighten and resize change the pixels (<see cref="Committed"/>), keeping a short
/// undo history. Straightening is kept "live" (re-rendered from the unrotated pixels) until another edit is
/// made or another picture is selected. Brightness/colour are kept as settings and applied when displaying
/// and saving, so they can be changed freely without losing quality.
/// </remarks>
public sealed class ImageItem : IDisposable
{
    public const int MaxUndo = 5;

    /// <summary>Earlier pixels, with the brightness/colour settings that went with them.</summary>
    private sealed record UndoStep(Bitmap Pixels, int Brightness, int Colour, bool BlackAndWhite, Levels? Levels, int Sharpen);
    private readonly List<UndoStep> _undo = [];
    private Bitmap? _straightened;
    private bool _changedBeyondHistory;

    public ImageItem(string path, Size headerSize)
    {
        FilePath = path;
        OriginalFileName = Path.GetFileName(path);
        HeaderSize = headerSize;
    }

    /// <summary>
    /// A picture made in ImageEdit (such as a panorama) that has no file yet. It is written to
    /// <paramref name="path"/> when saved; until then it counts as unsaved.
    /// </summary>
    public ImageItem(string path, Bitmap pixels, PropertyItem[] properties, Bitmap? thumbnail) : this(path, pixels.Size)
    {
        SetLoaded(pixels, properties, thumbnail);
        IsNew = true;
    }

    /// <summary>True for a picture made in ImageEdit that has not been saved yet (there is no file).</summary>
    public bool IsNew { get; private set; }

    /// <summary>The file name the picture had when it was added to the carousel.</summary>
    public string OriginalFileName { get; }

    /// <summary>True when the user gave this picture a name themselves (not via "Rename all").</summary>
    public bool ManuallyRenamed { get; set; }

    /// <summary>
    /// True when the picture is (or will be, once saved) called something other than its original name.
    /// Saving a renamed picture overwrites its own file without asking. A new picture counts too, as
    /// saving it can't overwrite an original.
    /// </summary>
    public bool IsRenamed => IsNew || !string.Equals(Path.GetFileName(TargetPath), OriginalFileName, StringComparison.Ordinal);

    public string FilePath { get; private set; }
    public Size HeaderSize { get; }
    public string FileName => Path.GetFileName(FilePath);
    public string BaseName => Path.GetFileNameWithoutExtension(FilePath);
    public string Folder => Path.GetDirectoryName(FilePath)!;
    public string Extension => Path.GetExtension(FilePath);
    public bool IsPng => ImageIO.IsPng(FilePath);

    /// <summary>Approximate memory needed once decoded.</summary>
    public long EstimatedBytes => (long)HeaderSize.Width * HeaderSize.Height * (IsPng ? 4 : 3);

    /// <summary>Pixels after all committed edits (excluding a live straighten).</summary>
    public Bitmap? Committed { get; private set; }

    /// <summary>What is shown and saved (before colour adjustments).</summary>
    public Bitmap? Image => _straightened ?? Committed;

    public PropertyItem[] Properties { get; private set; } = [];
    public Bitmap? Thumbnail { get; private set; }
    public bool IsLoaded => Committed != null;
    public bool IsRemoved { get; private set; }

    public double Angle { get; private set; }
    public bool AngleCropsCorners { get; private set; } = true;
    public int Brightness { get; set; }
    public int Colour { get; set; } = 100;
    public bool BlackAndWhite { get; set; }

    /// <summary>Tone correction from "Auto correct", or null. Applied with the other adjustments.</summary>
    public Levels? Levels { get; set; }

    /// <summary>New file name (no extension), applied when saved.</summary>
    public string? PendingName { get; set; }

    public string DisplayName => PendingName != null ? PendingName + Extension : FileName;
    public string TargetPath => PendingName == null ? FilePath : Path.Combine(Folder, PendingName + Extension);
    public Size Size => Image?.Size ?? HeaderSize;

    /// <summary>Sharpening 0..100 (0 = none). Changes pixels, so it is applied when saving (and previewed).</summary>
    public int Sharpen { get; set; }

    public bool HasAdjustments => Brightness != 0 || Colour != 100 || BlackAndWhite || Levels != null || Sharpen != 0;
    public bool PixelsChanged => IsNew || _changedBeyondHistory || _undo.Count > 0 || _straightened != null || HasAdjustments;
    public bool IsDirty => PixelsChanged || PendingName != null;
    public bool CanUndo => _straightened != null || _undo.Count > 0;

    public Adjustment? Adjustment => ImageOps.AdjustmentFor(Brightness, Colour, BlackAndWhite, Levels);

    /// <summary>Sets freshly loaded pixels, discarding all edits (also used by Revert).</summary>
    public void SetLoaded(Bitmap bitmap, PropertyItem[] properties, Bitmap? thumbnail)
    {
        DisposePixels();
        Committed = bitmap;
        Properties = properties;
        SetThumbnail(thumbnail);
        Angle = 0;
        Brightness = 0;
        Colour = 100;
        BlackAndWhite = false;
        Levels = null;
        Sharpen = 0;
        PendingName = null;
        _changedBeyondHistory = false;
    }

    public void SetThumbnail(Bitmap? thumbnail)
    {
        var old = Thumbnail;
        Thumbnail = thumbnail;
        if (!ReferenceEquals(old, thumbnail)) old?.Dispose();
    }

    /// <summary>Sets the live straighten angle (degrees, positive = clockwise), re-rendering from the unrotated pixels.</summary>
    public void SetStraighten(double angle, bool cropCorners)
    {
        var old = _straightened;
        _straightened = Math.Abs(angle) < 0.001 ? null : ImageOps.Straighten(Committed!, angle, cropCorners);
        Angle = _straightened == null ? 0 : angle;
        AngleCropsCorners = cropCorners;
        old?.Dispose();
    }

    /// <summary>Makes a live straighten permanent (undoable).</summary>
    public void CommitStraighten()
    {
        if (_straightened == null) return;
        PushUndo(Committed!);
        Committed = _straightened;
        _straightened = null;
        Angle = 0;
    }

    /// <summary>Applies a pixel operation to <see cref="Image"/> (undoable).</summary>
    public void ApplyGeometry(Func<Bitmap, Bitmap> operation)
    {
        CommitStraighten();
        var result = operation(Committed!);
        PushUndo(Committed!);
        Committed = result;
    }

    /// <summary>
    /// Applies an operation that bakes the brightness/colour settings into the pixels itself
    /// (so they are reset to neutral afterwards). Undo restores both the pixels and the settings.
    /// </summary>
    public void ApplyWithAdjustmentsBaked(Func<Bitmap, Bitmap> operation)
    {
        CommitStraighten();
        var result = operation(Committed!);
        PushUndo(Committed!);
        Committed = result;
        Brightness = 0;
        Colour = 100;
        BlackAndWhite = false;
        Levels = null;
        Sharpen = 0;
    }

    /// <summary>Replaces the pixels with a result already computed from <see cref="Image"/> (undoable).</summary>
    public void ReplaceImage(Bitmap result)
    {
        CommitStraighten();
        PushUndo(Committed!);
        Committed = result;
    }

    private void PushUndo(Bitmap bitmap)
    {
        _undo.Add(new UndoStep(bitmap, Brightness, Colour, BlackAndWhite, Levels, Sharpen));
        while (_undo.Count > MaxUndo)
        {
            _undo[0].Pixels.Dispose();
            _undo.RemoveAt(0);
            _changedBeyondHistory = true;
        }
    }

    public bool Undo()
    {
        if (_straightened != null)
        {
            _straightened.Dispose();
            _straightened = null;
            Angle = 0;
            return true;
        }
        if (_undo.Count == 0) return false;
        Committed!.Dispose();
        var step = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Committed = step.Pixels;
        Brightness = step.Brightness;
        Colour = step.Colour;
        BlackAndWhite = step.BlackAndWhite;
        Levels = step.Levels;
        Sharpen = step.Sharpen;
        return true;
    }

    /// <summary>Frees the undo history (to save memory) but remembers that the pixels were changed.</summary>
    public void ClearUndo()
    {
        if (_undo.Count > 0) _changedBeyondHistory = true;
        foreach (var step in _undo) step.Pixels.Dispose();
        _undo.Clear();
    }

    /// <summary>Called when another picture is selected: bakes in the straighten and frees undo memory.</summary>
    public void Leave()
    {
        if (!IsLoaded) return;
        CommitStraighten();
        ClearUndo();
    }

    /// <summary>
    /// Records a successful save. <paramref name="saved"/> holds the saved pixels (colour adjustments now
    /// baked in), or null if only the name changed.
    /// </summary>
    public void MarkSaved(Bitmap? saved, string path)
    {
        if (saved != null)
        {
            DisposePixels();
            Committed = saved;
            Angle = 0;
            Brightness = 0;
            Colour = 100;
            BlackAndWhite = false;
            Levels = null;
            Sharpen = 0;
        }
        foreach (var step in _undo) step.Pixels.Dispose();
        _undo.Clear();
        _changedBeyondHistory = false;
        IsNew = false;
        PendingName = null;
        FilePath = path;
    }

    private void DisposePixels()
    {
        _straightened?.Dispose();
        _straightened = null;
        foreach (var step in _undo) step.Pixels.Dispose();
        _undo.Clear();
        Committed?.Dispose();
        Committed = null;
    }

    public void Dispose()
    {
        IsRemoved = true;
        DisposePixels();
        SetThumbnail(null);
    }
}
