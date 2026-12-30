using HantekDso.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace HantekDso.App.Services;

/// <summary>UI presentation of one activity entry (see ActivityList's DataTemplate).</summary>
public sealed class ActivityItem
{
    public ActivityItem(ActivityEntry entry)
    {
        Source = entry.Source.ToUpperInvariant();
        Message = entry.Message;
        Detail = entry.Detail ?? string.Empty;
        TimeText = entry.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        DetailVisibility = string.IsNullOrWhiteSpace(entry.Detail) ? Visibility.Collapsed : Visibility.Visible;
        Level = entry.Level;

        (Color badge, Color badgeText) = entry.Source switch
        {
            "MCP" => (Color.FromArgb(255, 14, 54, 74), Color.FromArgb(255, 125, 211, 252)),
            "Host" => (Color.FromArgb(255, 45, 35, 84), Color.FromArgb(255, 196, 181, 253)),
            _ => entry.Level switch
            {
                "success" => (Color.FromArgb(255, 14, 58, 46), Color.FromArgb(255, 110, 231, 183)),
                "warn" => (Color.FromArgb(255, 62, 46, 14), Color.FromArgb(255, 253, 211, 77)),
                "error" => (Color.FromArgb(255, 66, 22, 27), Color.FromArgb(255, 252, 165, 165)),
                _ => (Color.FromArgb(255, 24, 39, 64), Color.FromArgb(255, 147, 197, 253)),
            },
        };

        BadgeBrush = new SolidColorBrush(badge);
        BadgeForegroundBrush = new SolidColorBrush(badgeText);
        MessageBrush = new SolidColorBrush(entry.Level == "error"
            ? Color.FromArgb(255, 252, 165, 165)
            : Color.FromArgb(255, 226, 232, 240));
    }

    public string Source { get; }
    public string Message { get; }
    public string Detail { get; }
    public string TimeText { get; }
    public string Level { get; }
    public Visibility DetailVisibility { get; }
    public Brush BadgeBrush { get; }
    public Brush BadgeForegroundBrush { get; }
    public Brush MessageBrush { get; }
}
