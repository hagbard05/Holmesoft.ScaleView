using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Specialized;
using Windows.Foundation;
using ScaleView.App.ViewModels;

namespace ScaleView.App.Controls;

public sealed class ProportionalWrapLayout : VirtualizingLayout
{
	public ProportionalWrapLayout()
	{
	}


	private readonly Dictionary<int, UIElement> _realizedElements = [];
	private readonly Dictionary<int, Rect> _bounds = [];
	private double _contentHeight;

	protected override void InitializeForContextCore(VirtualizingLayoutContext virtualizingLayoutContext)
	{
		base.InitializeForContextCore(virtualizingLayoutContext);
	}

	protected override void UninitializeForContextCore(VirtualizingLayoutContext virtualizingLayoutContext)
	{
		base.UninitializeForContextCore(virtualizingLayoutContext);
	}

	public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
		nameof(HorizontalSpacing), typeof(double), typeof(ProportionalWrapLayout),
		new PropertyMetadata(12.0, OnLayoutPropertyChanged));

	public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
		nameof(VerticalSpacing), typeof(double), typeof(ProportionalWrapLayout),
		new PropertyMetadata(12.0, OnLayoutPropertyChanged));

	public static readonly DependencyProperty LabelHeightProperty = DependencyProperty.Register(
		nameof(LabelHeight), typeof(double), typeof(ProportionalWrapLayout),
		new PropertyMetadata(48.0, OnLayoutPropertyChanged));

	public double HorizontalSpacing
	{
		get => (double)GetValue(HorizontalSpacingProperty);
		set => SetValue(HorizontalSpacingProperty, value);
	}

	public double VerticalSpacing
	{
		get => (double)GetValue(VerticalSpacingProperty);
		set => SetValue(VerticalSpacingProperty, value);
	}

	public double LabelHeight
	{
		get => (double)GetValue(LabelHeightProperty);
		set => SetValue(LabelHeightProperty, value);
	}

	protected override void OnItemsChangedCore(
		VirtualizingLayoutContext context,
		object source,
		NotifyCollectionChangedEventArgs args)
	{
		var isAppend = args.Action == NotifyCollectionChangedAction.Add &&
			args.NewStartingIndex >= _bounds.Count;
		if (!isAppend)
		{
			foreach (var element in _realizedElements.Values.Distinct())
			{
				context.RecycleElement(element);
			}

			_realizedElements.Clear();
			_bounds.Clear();
		}

		InvalidateMeasure();
	}

	protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
	{
		_bounds.Clear();
		var itemCount = context.ItemCount;
		var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0 ? availableSize.Width : 800.0;
		var viewport = context.RealizationRect;
		var rows = new List<List<(int Index, double Width, double IconSize)>>();
		var row = new List<(int Index, double Width, double IconSize)>();
		var rowWidth = 0.0;

		for (var index = 0; index < itemCount; index++)
		{
			var item = context.GetItemAt(index) as ISizableItem;
			var iconSize = Math.Clamp(item?.ScaledSizePx ?? 48.0, 48.0, 256.0);
			var itemWidth = Math.Max(176.0, iconSize);
			var nextWidth = row.Count == 0 ? itemWidth : rowWidth + HorizontalSpacing + itemWidth;
			if (row.Count > 0 && nextWidth > width)
			{
				rows.Add(row);
				row = [];
				rowWidth = 0;
			}

			row.Add((index, itemWidth, iconSize));
			rowWidth = row.Count == 1 ? itemWidth : rowWidth + HorizontalSpacing + itemWidth;
		}

		if (row.Count > 0)
		{
			rows.Add(row);
		}

		var visibleIndices = new HashSet<int>();
		var y = 0.0;
		foreach (var currentRow in rows)
		{
			var rowHeight = currentRow.Max(item => item.IconSize);
			var x = 0.0;
			foreach (var item in currentRow)
			{
				var itemHeight = item.IconSize + LabelHeight;
				var bounds = new Rect(x, y + rowHeight - item.IconSize, item.Width, itemHeight);
				_bounds[item.Index] = bounds;
				if (Intersects(bounds, viewport))
				{
					var element = context.GetOrCreateElementAt(item.Index);
					element.Measure(new Size(item.Width, itemHeight));
					_realizedElements[item.Index] = element;
					visibleIndices.Add(item.Index);
				}

				x += item.Width + HorizontalSpacing;
			}

			y += rowHeight + LabelHeight + VerticalSpacing;
		}

		foreach (var index in _realizedElements.Keys.Where(index => !visibleIndices.Contains(index)).ToArray())
		{
			context.RecycleElement(_realizedElements[index]);
			_realizedElements.Remove(index);
		}

		_contentHeight = rows.Count == 0 ? 0 : y - VerticalSpacing;
		return new Size(width, _contentHeight);
	}

	protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
	{
		foreach (var (index, element) in _realizedElements)
		{
			if (_bounds.TryGetValue(index, out var bounds))
			{
				element.Arrange(bounds);
			}
		}

		return new Size(finalSize.Width, _contentHeight);
	}

	private static bool Intersects(Rect item, Rect viewport) =>
		item.Right >= viewport.Left && item.Left <= viewport.Right &&
		item.Bottom >= viewport.Top && item.Top <= viewport.Bottom;

	private static void OnLayoutPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
	{
		if (sender is ProportionalWrapLayout layout)
		{
			layout.InvalidateMeasure();
		}
	}
}

