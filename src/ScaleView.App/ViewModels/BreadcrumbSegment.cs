namespace ScaleView.App.ViewModels;

public sealed record BreadcrumbSegment(string Name, string FullPath)
{
	public override string ToString() => Name;
}
