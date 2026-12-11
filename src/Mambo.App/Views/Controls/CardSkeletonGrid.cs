using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Mambo.App.Views.Controls;

/// <summary>首屏占位与内容共用横向 Fill 网格，仅按当前列数准备指定行数的卡片。</summary>
public sealed partial class CardSkeletonGrid : ItemsRepeater
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows), typeof(int), typeof(CardSkeletonGrid),
        new PropertyMetadata(2, (d, _) => ((CardSkeletonGrid)d).InvalidateMeasure()));
    public static readonly DependencyProperty LandscapeProperty = DependencyProperty.Register(nameof(Landscape), typeof(bool), typeof(CardSkeletonGrid),
        new PropertyMetadata(false, (d, _) => ((CardSkeletonGrid)d).ResetCards()));

    private readonly ObservableCollection<FrameworkElement> cards = [];

    public CardSkeletonGrid()
    {
        IsHitTestVisible = false;
        ItemsSource = cards;
    }

    public int Rows { get => (int)GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public bool Landscape { get => (bool)GetValue(LandscapeProperty); set => SetValue(LandscapeProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Layout is UniformGridLayout grid && double.IsFinite(availableSize.Width))
        {
            // UniformGridLayout 的 Fill 拉伸按完整列距计算列数（不额外加回末列间距）。
            // 这里只决定数据项个数；具体卡宽、行高、取整和间距仍由共享的 Layout 排布。
            var columns = Math.Max(1, (int)(availableSize.Width / (grid.MinItemWidth + grid.MinColumnSpacing)));
            if (grid.MaximumRowsOrColumns >= 0) columns = Math.Min(columns, Math.Max(1, grid.MaximumRowsOrColumns));
            var count = columns * Math.Max(0, Rows);
            while (cards.Count > count) cards.RemoveAt(cards.Count - 1);
            while (cards.Count < count) cards.Add(CardSkeleton.CreateAdaptive(Landscape));
        }
        return base.MeasureOverride(availableSize);
    }

    private void ResetCards()
    {
        if (cards.Count != 0) cards.Clear();
        InvalidateMeasure();
    }
}
