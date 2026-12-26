using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace OfflineAnswer;

// Shared 12x12 vector icons matching docs/ui-handoff/spec.json (1.5 stroke, round cap/join, no fill).
internal static class Icons
{
	private static readonly Geometry DownGeometry = Geometry.Parse("M2,4 L6,8.5 L10,4");
	private static readonly Geometry RightGeometry = Geometry.Parse("M4,2 L8.5,6 L4,10");
	private static readonly Geometry LeftGeometry = Geometry.Parse("M8,2 L3.5,6 L8,10");
	private static readonly Geometry TickGeometry = Geometry.Parse("M1.5,6 L4.5,9 L10.5,2.5");
	private static readonly Geometry CloseGeometry = Geometry.Parse("M2,2 L10,10 M10,2 L2,10");

	internal static Path Down(string strokeKey = "OAInk") => StrokePath(DownGeometry, strokeKey);
	internal static Path Right(string strokeKey = "OAInk") => StrokePath(RightGeometry, strokeKey);
	internal static Path Left(string strokeKey = "OAInk") => StrokePath(LeftGeometry, strokeKey);
	internal static Path Tick(string strokeKey = "OAAccentText") => StrokePath(TickGeometry, strokeKey);
	internal static Path Close(string strokeKey = "OAMuted") => StrokePath(CloseGeometry, strokeKey);

	internal static Control More(string fillKey = "OAInk")
	{
		var canvas = new Canvas
		{
			Width = 12,
			Height = 12,
			IsHitTestVisible = false,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center
		};
		foreach (double left in new[] { 1.0, 5.0, 9.0 })
		{
			var dot = new Ellipse
			{
				Width = 2,
				Height = 2,
				IsHitTestVisible = false
			};
			AppResources.BindBrush(dot, Shape.FillProperty, fillKey);
			Canvas.SetLeft(dot, left);
			Canvas.SetTop(dot, 5);
			canvas.Children.Add(dot);
		}
		return canvas;
	}

	internal static Grid CreateDropdownTriggerContent(
		string valueText,
		StyledElement host,
		out TextBlock valueBlock,
		out RotateTransform chevronRotate)
	{
		valueBlock = new TextBlock
		{
			Text = valueText,
			FontSize = 13,
			FontWeight = FontWeight.Normal,
			TextTrimming = TextTrimming.CharacterEllipsis,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0, 0, 6, 0)
		};
		AppResources.BindBrush(valueBlock, TextBlock.ForegroundProperty, "OAInk");

		chevronRotate = new RotateTransform(0);
		var chevron = Down("OAMuted");
		chevron.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
		chevron.RenderTransform = chevronRotate;

		var grid = new Grid
		{
			ColumnDefinitions = new ColumnDefinitions("*,Auto"),
			VerticalAlignment = VerticalAlignment.Center
		};
		grid.Children.Add(valueBlock);
		Grid.SetColumn(chevron, 1);
		grid.Children.Add(chevron);
		return grid;
	}

	private static Path StrokePath(Geometry data, string strokeKey)
	{
		var path = new Path
		{
			Width = 12,
			Height = 12,
			Data = data,
			StrokeThickness = 1.5,
			StrokeLineCap = PenLineCap.Round,
			StrokeJoin = PenLineJoin.Round,
			Fill = null,
			IsHitTestVisible = false,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center
		};
		AppResources.BindBrush(path, Shape.StrokeProperty, strokeKey);
		return path;
	}
}
