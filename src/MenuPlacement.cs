using System.Drawing;

namespace OfflineAnswer;

internal enum SubmenuSide { Right, Left, SameFrame }

internal readonly record struct SubmenuPlacement(SubmenuSide Side, Rectangle Bounds, double OriginYRatio);

internal enum DropdownDirection { Down, Up }

internal readonly record struct DropdownPlacement(DropdownDirection Direction, Rectangle Bounds);

internal static class MenuPlacement
{
	internal static Rectangle MenuBounds(Rectangle area, Rectangle avoid, Point anchor, Size size, int gap, bool preferAbove = false)
	{
		var x = anchor.X - size.Width / 2;
		var y = anchor.Y - size.Height / 2;
		Rectangle[] candidates =
		[
			new(x, avoid.Top - gap - size.Height, size.Width, size.Height),
			new(avoid.Left - gap - size.Width, y, size.Width, size.Height),
			new(avoid.Right + gap, y, size.Width, size.Height),
			new(x, avoid.Bottom + gap, size.Width, size.Height)
		];
		if (preferAbove && candidates[0].Top >= area.Top + gap)
			return Fit(area, candidates[0], gap);
		return candidates.Select(r => Fit(area, r, gap))
			.OrderBy(r => { var overlap = Rectangle.Intersect(r, avoid); return overlap.Width * overlap.Height; })
			.ThenBy(r => Math.Abs(r.Left + r.Width / 2 - anchor.X) + Math.Abs(r.Top + r.Height / 2 - anchor.Y))
			.First();
	}

	internal static SubmenuSide PreferredTraySide(
		Rectangle workArea,
		Rectangle parentBounds,
		int popupWidthPx,
		int sideGapPx,
		int outerPaddingPx)
	{
		if (parentBounds.Right + sideGapPx + popupWidthPx <= workArea.Right - outerPaddingPx)
			return SubmenuSide.Right;
		if (parentBounds.Left - sideGapPx - popupWidthPx >= workArea.Left + outerPaddingPx)
			return SubmenuSide.Left;
		return SubmenuSide.SameFrame;
	}

	internal static SubmenuPlacement SideSubmenuBounds(
		Rectangle workArea,
		Rectangle parentBounds,
		Rectangle triggerBounds,
		Size popupSize,
		int sideGap,
		int outerPadding,
		int topInset)
	{
		SubmenuSide side = PreferredTraySide(workArea, parentBounds, popupSize.Width, sideGap, outerPadding);
		if (side == SubmenuSide.SameFrame)
			return new SubmenuPlacement(SubmenuSide.SameFrame, parentBounds, 0.5);

		int x = side == SubmenuSide.Right
			? parentBounds.Right + sideGap
			: parentBounds.Left - sideGap - popupSize.Width;

		int maxHeight = Math.Max(40, workArea.Height - 2 * outerPadding);
		int height = Math.Min(popupSize.Height, maxHeight);
		int idealY = triggerBounds.Top - topInset;
		int minY = workArea.Top + outerPadding;
		int maxY = Math.Max(minY, workArea.Bottom - outerPadding - height);
		int y = Math.Clamp(idealY, minY, maxY);

		double triggerCenterY = triggerBounds.Top + triggerBounds.Height / 2.0;
		double originYRatio = Math.Clamp((triggerCenterY - y) / Math.Max(1.0, height), 0.05, 0.95);
		return new SubmenuPlacement(side, new Rectangle(x, y, popupSize.Width, height), originYRatio);
	}

	internal static DropdownPlacement DropdownBounds(
		Rectangle workArea,
		Rectangle triggerBounds,
		Size popupSize,
		int verticalGap,
		int outerPadding)
	{
		int width = Math.Min(popupSize.Width, Math.Max(120, workArea.Width - 2 * outerPadding));
		int minX = workArea.Left + outerPadding;
		int maxX = Math.Max(minX, workArea.Right - outerPadding - width);
		int x = Math.Clamp(triggerBounds.Right - width, minX, maxX);

		int spaceBelow = Math.Max(0, workArea.Bottom - outerPadding - (triggerBounds.Bottom + verticalGap));
		int spaceAbove = Math.Max(0, triggerBounds.Top - verticalGap - (workArea.Top + outerPadding));

		DropdownDirection direction;
		int height;
		int y;

		if (popupSize.Height <= spaceBelow)
		{
			direction = DropdownDirection.Down;
			height = popupSize.Height;
			y = triggerBounds.Bottom + verticalGap;
		}
		else if (popupSize.Height <= spaceAbove)
		{
			direction = DropdownDirection.Up;
			height = popupSize.Height;
			y = triggerBounds.Top - verticalGap - height;
		}
		else if (spaceBelow >= spaceAbove)
		{
			direction = DropdownDirection.Down;
			height = Math.Min(popupSize.Height, Math.Max(80, spaceBelow));
			y = triggerBounds.Bottom + verticalGap;
		}
		else
		{
			direction = DropdownDirection.Up;
			height = Math.Min(popupSize.Height, Math.Max(80, spaceAbove));
			y = Math.Max(workArea.Top + outerPadding, triggerBounds.Top - verticalGap - height);
		}

		return new DropdownPlacement(direction, new Rectangle(x, y, width, height));
	}

	private static Rectangle Fit(Rectangle area, Rectangle bounds, int gap)
	{
		int width = Math.Min(bounds.Width, area.Width - 2 * gap);
		int height = Math.Min(bounds.Height, area.Height - 2 * gap);
		return new Rectangle(
			Math.Clamp(bounds.X, area.Left + gap, area.Right - gap - width),
			Math.Clamp(bounds.Y, area.Top + gap, area.Bottom - gap - height), width, height);
	}
}
