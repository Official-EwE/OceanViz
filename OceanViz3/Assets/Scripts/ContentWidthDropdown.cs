using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3
{
    /// <summary>
    /// Opens a DropdownField's list as wide as its longest formatted entry instead of the field's width,
    /// so long entries such as species availability reasons stay readable in the narrow side panel.
    /// DropdownField always opens at its own width, so this replaces its menu with a content-sized one.
    /// </summary>
    public static class ContentWidthDropdown
    {
        public static void Attach(DropdownField field)
        {
            Debug.Assert(field != null, "Content-width dropdowns require a field.");
            // Trickle-down runs before the field's own handlers, so its fixed-width menu never opens.
            field.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button == (int)MouseButton.LeftMouse)
                {
                    evt.StopImmediatePropagation();
                    Show(field);
                }
            }, TrickleDown.TrickleDown);
            field.RegisterCallback<NavigationSubmitEvent>(evt =>
            {
                evt.StopImmediatePropagation();
                Show(field);
            }, TrickleDown.TrickleDown);
        }

        private static void Show(DropdownField field)
        {
            GenericDropdownMenu menu = new GenericDropdownMenu();
            foreach (string choice in field.choices)
            {
                string label = choice;
                if (field.formatListItemCallback != null)
                {
                    label = field.formatListItemCallback(choice);
                }
                menu.AddItem(label, choice == field.value, () => field.value = choice);
            }
            menu.DropDown(field.worldBound, field, DropdownMenuSizeMode.Content);
        }
    }
}
