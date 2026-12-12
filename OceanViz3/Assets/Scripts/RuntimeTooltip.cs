using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3
{
    /// <summary>
    /// Displays UI Toolkit tooltip text in the running application, including disabled fields.
    /// The non-interactive label stays inside the document and hides on input or layout changes.
    /// </summary>
    public sealed class RuntimeTooltip
    {
        private readonly VisualElement root;
        private readonly Label label;
        private Vector2 pointerPosition;

        public RuntimeTooltip(VisualElement documentRoot)
        {
            Debug.Assert(documentRoot != null, "Runtime tooltips require a document root.");
            root = documentRoot;
            label = new Label { name = "RuntimeTooltip", pickingMode = PickingMode.Ignore };
            label.AddToClassList("runtime-tooltip");
            root.Add(label);
            Hide();
            root.RegisterCallback<PointerMoveEvent>(OnPointerMove, TrickleDown.TrickleDown);
            root.RegisterCallback<PointerLeaveEvent>(_ => Hide());
            root.RegisterCallback<PointerDownEvent>(_ => Hide(), TrickleDown.TrickleDown);
            root.RegisterCallback<WheelEvent>(_ => Hide(), TrickleDown.TrickleDown);
            root.RegisterCallback<KeyDownEvent>(_ => Hide(), TrickleDown.TrickleDown);
            root.RegisterCallback<GeometryChangedEvent>(_ => Hide());
            root.RegisterCallback<DetachFromPanelEvent>(_ => Hide());
            label.RegisterCallback<GeometryChangedEvent>(_ => Position());
        }

        public void Hide()
        {
            label.style.display = DisplayStyle.None;
        }

        private void OnPointerMove(PointerMoveEvent evt)
        {
            VisualElement element = evt.target as VisualElement;
            while (element != null && element != root && string.IsNullOrWhiteSpace(element.tooltip))
            {
                element = element.parent;
            }
            if (element == null || element == root)
            {
                Hide();
                return;
            }

            pointerPosition = root.WorldToLocal(evt.position);
            label.text = element.tooltip;
            label.style.display = DisplayStyle.Flex;
            label.BringToFront();
            Position();
        }

        private void Position()
        {
            float width = label.resolvedStyle.width;
            float height = label.resolvedStyle.height;
            // Use the styled width until UI Toolkit has measured the first visible label.
            if (float.IsNaN(width)) width = 300.0f;
            if (float.IsNaN(height)) height = 80.0f;
            float x = pointerPosition.x + 18.0f;
            float y = pointerPosition.y + 22.0f;
            if (x + width > root.contentRect.width - 8.0f) x = pointerPosition.x - width - 18.0f;
            if (y + height > root.contentRect.height - 8.0f) y = pointerPosition.y - height - 12.0f;
            label.style.left = Mathf.Max(8.0f, x);
            label.style.top = Mathf.Max(8.0f, y);
        }
    }
}
