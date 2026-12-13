using Microsoft.UI.Composition;

namespace Mambo.App.Shell;

/// <summary>参与首页 Hero 与详情页无缝衔接的页面：按 Hero 文案区与下方对齐卡片区分层做 GPU 合成过渡。</summary>
internal interface IHeroTransitionPage
{
    void PrepareHeroEntrance();
    void AnimateHeroTransition(Compositor compositor, bool incoming);
    void ResetHeroTransition();
}
