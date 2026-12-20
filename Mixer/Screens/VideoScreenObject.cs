using System.Globalization;
using HaishinKit.Mixer.Screens.Scene;

namespace HaishinKit.Mixer.Screens;

/// <summary>A portable scene placement referencing a logical video track rather than a device.</summary>
public sealed record VideoScreenObject
{
    public VideoScreenObject(int track) { VideoTrackRegistry.ValidateTrack(track); Track = track; }
    public int Track { get; }
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Video";
    public ScreenPlacement Placement { get; init; } = new(0,0,1280,720,true);
    public int ZIndex { get; init; }
    public bool IsVisible { get; init; } = true;
    public byte Opacity { get; init; } = 255;
    /// <summary>Corner radius in composition pixels, limited at draw time to half the shorter side.</summary>
    public double CornerRadius { get; init => field = double.IsFinite(value) && value > 0 ? value : 0; }
    public ScreenObject CreateScreenObject(VideoTrackRegistry tracks) => new(Id,Name,Placement,
        Video: tracks.Source(Track),ZIndex:ZIndex,IsVisible:IsVisible,Opacity:Opacity) { CornerRadius = CornerRadius };
    /// <summary>Restores an explicit top-left placement from a portable video snapshot.</summary>
    public static VideoScreenObject Restore(ScreenObjectSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if(snapshot.Type!="video" || snapshot.Children.Count!=0 || snapshot.HorizontalAlignment!=0 || snapshot.VerticalAlignment!=0 ||
            snapshot.Size.Width<=0 || snapshot.Size.Height<=0 ||
            !int.TryParse(snapshot.Elements.GetValueOrDefault("track","0"),NumberStyles.None,CultureInfo.InvariantCulture,out var track))
            throw new ArgumentException("Expected an explicitly sized, top-left video snapshot.",nameof(snapshot));
        return new VideoScreenObject(track)
        {
            Id=Guid.TryParse(snapshot.Id,out var id) && id!=Guid.Empty ? id:Guid.NewGuid(),
            Name=snapshot.Elements.GetValueOrDefault("name","Video"),
            Placement=new(snapshot.LayoutMargin.Left,snapshot.LayoutMargin.Top,snapshot.Size.Width,snapshot.Size.Height,
                snapshot.Elements.GetValueOrDefault("preservesAspectRatio","true")=="true"),
            IsVisible=snapshot.IsVisible,
            CornerRadius=snapshot.CornerRadius,
            Opacity=byte.TryParse(snapshot.Elements.GetValueOrDefault("opacity"),out var opacity)?opacity:(byte)255
        };
    }
    public ScreenObjectSnapshot Capture() => new("video",Id.ToString(),new(Placement.Width,Placement.Height),IsVisible,
        new(Placement.Y,Placement.X,0,0),0,0,new Dictionary<string,string>
        {
            ["name"]=Name, ["track"]=Track.ToString(CultureInfo.InvariantCulture),
            ["preservesAspectRatio"]=Placement.Fit ? "true":"false",
            ["opacity"]=Opacity.ToString(CultureInfo.InvariantCulture)
        },[], CornerRadius);
}
