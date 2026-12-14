namespace SmartGrid.Web.Components.Grid;

public enum SelectionKind { Bus, Branch, Switch }

public sealed record Selection(SelectionKind Kind, int Index);
