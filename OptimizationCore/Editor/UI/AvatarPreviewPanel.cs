using System;
using SHIKI.UI;
using UnityEngine.UIElements;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Wraps <see cref="AvatarPreviewView"/> in a card with the same Front/Side/Back segmented
    /// control and reset button that the Avatar Transmute optimization pages use. The caller owns
    /// the card so it can keep its own title, CSS classes and page layout.
    /// </summary>
    public sealed class AvatarPreviewPanel : IDisposable
    {
        private bool disposed;

        public AvatarPreviewPanel(ShikiCard card, AvatarPreviewMode mode, AvatarPreviewStrings strings,
            Func<OptimizationConfig> configProvider, string canvasClass = null)
        {
            if (card == null) throw new ArgumentNullException(nameof(card));
            Strings = strings ?? new AvatarPreviewStrings();
            Card = card;

            Host = new VisualElement { name = "avatar-preview-host" };
            if (!string.IsNullOrEmpty(canvasClass)) Host.AddToClassList(canvasClass);
            Host.style.flexGrow = 1f;
            Host.style.minHeight = new Length(280f, LengthUnit.Pixel);
            Host.style.width = Length.Percent(100f);
            Host.style.minWidth = 0f;
            card.Body.Add(Host);

            View = new AvatarPreviewView(Host, mode, Strings) { ConfigProvider = configProvider };

            CameraViews = new ShikiSegmented(Strings.CameraViews);
            CameraViews.name = "avatar-preview-views";
            CameraViews.AddToClassList("avatar-preview-views");
            Card.HeaderActions.Add(CameraViews);

            ResetViewButton = new ShikiButton(Strings.ResetView, ShikiButtonVariant.Ghost, onClick: () =>
            {
                CameraViews.SetValueWithoutNotify(0);
                View.ResetView();
            });
            ResetViewButton.AddToClassList("avatar-preview-reset");
            Card.HeaderActions.Add(ResetViewButton);

            CameraViews.RegisterValueChangedCallback(evt => View.SetViewIndex(evt.newValue));
            View.ViewReset += () => CameraViews.SetValueWithoutNotify(0);
        }

        public ShikiCard Card { get; }
        public VisualElement Host { get; }
        public AvatarPreviewView View { get; }
        public AvatarPreviewStrings Strings { get; }
        public ShikiSegmented CameraViews { get; }
        public ShikiButton ResetViewButton { get; }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            View.Dispose();
        }
    }
}
