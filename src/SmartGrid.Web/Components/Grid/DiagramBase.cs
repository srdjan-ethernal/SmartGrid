using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

/// <summary>What the one-line diagrams of both networks share: moving, zooming and selecting.</summary>
public abstract class DiagramBase : GridComponentBase, IAsyncDisposable
{
    protected const double MinWidth = 500;

    [Inject] private IJSRuntime Js { get; set; } = default!;
    [Parameter] public Selection? Selected { get; set; }
    [Parameter] public EventCallback<Selection> SelectedChanged { get; set; }

    protected ElementReference Svg;
    private IJSObjectReference? _module, _handle;
    private DotNetObjectReference<DiagramBase>? _self;
    private Selection? _shown;

    /// <summary>The whole network, and the part of it on the screen.</summary>
    protected DiagramRect Whole { get; private set; }
    protected DiagramRect View { get; private set; }
    protected bool IsWhole => View == Whole;

    /// <summary>Where the element stands, null when it is not on this diagram.</summary>
    protected abstract DiagramPoint? Place(Selection s);

    /// <summary>The view has changed. Only what is in the area is to be drawn.</summary>
    protected abstract void Choose(DiagramRect area);

    /// <summary>The picture does not show single elements, so a selected one has to be zoomed in.</summary>
    protected virtual bool IsOverview => false;

    protected void Start(DiagramRect whole)
    {
        Whole = whole;
        Show(whole);
    }

    protected override void OnParametersSet()
    {
        if (_shown == Selected) return;
        _shown = Selected;
        // A selection made elsewhere on the page, or at the other end of a tie, is brought into view.
        if (Selected is { } s && Place(s) is { } p && (IsOverview || !View.Contains(p))) Center(p, Math.Min(View.Width, 1600));
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            _module = await Js.InvokeAsync<IJSObjectReference>("import", "./Components/Grid/GridDiagram.razor.js");
            _self = DotNetObjectReference.Create(this);
            _handle = await _module.InvokeAsync<IJSObjectReference>("attach", Svg, _self);
        }
        catch (JSDisconnectedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        try
        {
            if (_handle is not null) { await _handle.InvokeVoidAsync("detach"); await _handle.DisposeAsync(); }
            if (_module is not null) await _module.DisposeAsync();
        }
        catch (JSDisconnectedException) { }
        _self?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The browser moves the picture itself and reports where it stopped. Returns the accepted view.</summary>
    [JSInvokable]
    public string SetView(double x, double y, double width)
    {
        Show(new DiagramRect(x, y, width, 0));
        StateHasChanged();
        return ViewBox(View);
    }

    /// <summary>Click on the overview.</summary>
    [JSInvokable]
    public void ZoomAt(double x, double y)
    {
        Center(new DiagramPoint(x, y), 1600);
        StateHasChanged();
    }

    /// <summary>A turning point of a route being drawn was dropped. With add, a new one comes after the turn of the index.</summary>
    [JSInvokable]
    public Task DropTurn(bool add, int index, double x, double y) => OnTurnDropped(add, index, new DiagramPoint(x, y));

    [JSInvokable]
    public Task RemoveTurn(int index) => OnTurnRemoved(index);

    /// <summary>A pin that marks a place, such as that of a customer who called, was dropped.</summary>
    [JSInvokable]
    public Task DropPin(double x, double y) => OnPinDropped(new DiagramPoint(x, y));

    protected virtual Task OnPinDropped(DiagramPoint at) => Task.CompletedTask;
    protected virtual Task OnTurnDropped(bool add, int index, DiagramPoint at) => Task.CompletedTask;
    protected virtual Task OnTurnRemoved(int index) => Task.CompletedTask;

    protected void Zoom(double factor) => Center(new(View.X + View.Width / 2, View.Y + View.Height / 2), View.Width * factor);

    protected void Center(DiagramPoint p, double width) =>
        Show(new DiagramRect(p.X - width / 2, p.Y - width * Whole.Height / Whole.Width / 2, width, 0));

    protected void Show(DiagramRect wanted)
    {
        if (!double.IsFinite(wanted.X + wanted.Y + wanted.Width)) return;
        View = DiagramRect.View(Whole, wanted.X, wanted.Y, wanted.Width, MinWidth);
        var (width, height) = (View.Width, View.Height);
        // With a margin, so that a moved picture has no empty edge.
        Choose(new DiagramRect(View.X - width * 0.2, View.Y - height * 0.2, width * 1.4, height * 1.4));
    }

    protected Task GoAsync(Selection selection)
    {
        if (Place(selection) is { } p) Center(p, Math.Min(View.Width, 1600));
        return SelectedChanged.InvokeAsync(selection);
    }

    protected string SelectedClass(SelectionKind kind, int index) => Selected == new Selection(kind, index) ? "selected" : "";

    protected Task Select(SelectionKind kind, int index) => SelectedChanged.InvokeAsync(new Selection(kind, index));

    protected Task OnKey(KeyboardEventArgs e, SelectionKind kind, int index) =>
        e.Key is "Enter" or " " ? Select(kind, index) : Task.CompletedTask;

    // Razor treats <text> as its own directive, so SVG text has to be emitted by hand.
    protected static RenderFragment SvgText(string css, double x, double y, string anchor, string content, double? size = null) => builder =>
    {
        builder.OpenElement(0, "text");
        builder.AddAttribute(1, "class", css);
        builder.AddAttribute(2, "x", N(x));
        builder.AddAttribute(3, "y", N(y));
        builder.AddAttribute(4, "text-anchor", anchor);
        if (size is { } s) builder.AddAttribute(5, "style", $"font-size:{N(s)}px");
        builder.AddContent(6, content);
        builder.CloseElement();
    };

    protected static string ViewBox(DiagramRect r) => $"{N(r.X)} {N(r.Y)} {N(r.Width)} {N(r.Height)}";
    protected static string Points(IEnumerable<DiagramPoint> line) => string.Join(" ", line.Select(p => $"{N(p.X)},{N(p.Y)}"));
}
