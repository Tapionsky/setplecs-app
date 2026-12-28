using System.Collections.ObjectModel;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;

namespace Setplecs.App.ViewModels;

public enum FolderNodeKind { Folder, Connection }

/// <summary>Node in the sidebar tree: a folder or a connection (one profile of a device).</summary>
public sealed class FolderNodeViewModel : ObservableObject
{
    private FolderNodeViewModel(FolderNodeKind kind, Folder? folder, InventoryRow? row, string name, string path)
    {
        Kind = kind; Folder = folder; Row = row; Name = name; Path = path;
    }

    public static FolderNodeViewModel ForFolder(Folder f, string path) => new(FolderNodeKind.Folder, f, null, f.Name, path);
    public static FolderNodeViewModel ForConnection(InventoryRow r) => new(FolderNodeKind.Connection, null, r, r.Asset.Name, r.FolderPath ?? r.Asset.Name);

    public FolderNodeKind Kind { get; }
    public Folder? Folder { get; }
    public InventoryRow? Row { get; }
    public bool IsFolder => Kind == FolderNodeKind.Folder;
    public bool IsConnection => Kind == FolderNodeKind.Connection;
    /// <summary>Folder id (null for connections).</summary>
    public Guid? Id => Folder?.Id;
    public string Name { get; }
    /// <summary>Folder path (“Head office / Firewalls”).</summary>
    public string Path { get; }
    public ObservableCollection<FolderNodeViewModel> Children { get; } = [];

    public string ProtocolText => Row is null ? "" : Core.Model.ProtocolText.Short(Row.Profile);
    /// <summary>Operating system of the device (connections); its logo replaces the protocol icon if there is one.</summary>
    public string? OsName => Row?.Asset.OsName;
    public bool HasOsIcon => IsConnection && OsIcons.SlugFor(OsName) != null;
    public string IconKey => Row?.Profile.Protocol switch
    {
        null => "I.Folder",
        Protocol.Rdp => "I.Monitor",
        Protocol.Sftp => "I.Folder",
        Protocol.Https => "I.Globe",
        Protocol.Serial => "I.Serial",
        Protocol.Database => "I.Database",
        _ => "I.Prompt",
    };
    /// <summary>The folder's own color (null = the theme's).</summary>
    public string? Color => Folder?.Color;
    public bool HasColor => Color != null;
    /// <summary>Stroke of the folder icon.</summary>
    public System.Windows.Media.Brush? FolderStroke => Color is { } c ? Brush(c, 0xFF) : null;
    /// <summary>Soft fill of the icon so that the color can be told apart at a glance.</summary>
    public System.Windows.Media.Brush? FolderFill => Color is { } c ? Brush(c, 0x55) : null;

    private static System.Windows.Media.Brush Brush(string hex, byte alpha)
    {
        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        c.A = alpha;
        var b = new System.Windows.Media.SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public string ToolTipText => Row is { } r ? $"{r.Asset.Name} · {r.Asset.Host}:{r.Profile.Port} · {ProtocolText}" + (r.Asset.OsName is { } os ? $" · {os}" : "") : Path;

    /// <summary>Stable key to keep the selection between reloads.</summary>
    public string Key => Row is { } r ? "p:" + r.Profile.Id : "f:" + Folder!.Id;

    private int _count;
    /// <summary>Connections in the folder, including those in its subfolders.</summary>
    public int Count { get => _count; set { if (Set(ref _count, value)) Raise(nameof(AccessibleName)); } }

    private bool _hasSession;
    /// <summary>There is at least one equivalent open session (green dot).</summary>
    public bool HasSession
    {
        get => _hasSession;
        set { if (Set(ref _hasSession, value)) { Raise(nameof(ShowProtocol)); Raise(nameof(AccessibleName)); } }
    }
    public bool ShowProtocol => IsConnection && !HasSession;

    public string AccessibleName => IsFolder
        ? L.F($"Folder {Path}, {Count} connections") + (HasColor ? $", color {FolderColors.NameOf(Color)}" : "")
        : $"{Name}, {ProtocolText}, {Row!.Asset.Host}" + (HasSession ? L.T(", open session") : "");

    private bool _expanded;
    public bool IsExpanded { get => _expanded; set => Set(ref _expanded, value); }
    private bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    private bool _dropTarget;
    /// <summary>Highlighted while something is dragged over it.</summary>
    public bool IsDropTarget { get => _dropTarget; set => Set(ref _dropTarget, value); }
}
