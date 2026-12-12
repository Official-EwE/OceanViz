using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3
{
    /// <summary>
    /// Small modal card that asks the user to confirm an action that cannot be undone,
    /// such as removing every species group. Built in code so any UI document can host one.
    /// Escape cancels it through <see cref="TryCancel"/>.
    /// </summary>
    public sealed class ConfirmationDialog
    {
        private readonly VisualElement overlay;
        private readonly Label titleLabel;
        private readonly Label messageLabel;
        private readonly Button confirmButton;
        private Action pendingConfirm;
        private Action pendingCancel;

        public bool IsOpen => overlay.style.display == DisplayStyle.Flex;

        public ConfirmationDialog(VisualElement parent, string name)
        {
            Debug.Assert(parent != null, "ConfirmationDialog requires a parent element.");

            overlay = new VisualElement();
            overlay.name = name;
            overlay.style.position = Position.Absolute;
            overlay.style.left = 0;
            overlay.style.right = 0;
            overlay.style.top = 0;
            overlay.style.bottom = 0;
            overlay.style.alignItems = Align.Center;
            overlay.style.justifyContent = Justify.Center;
            overlay.style.backgroundColor = new Color(0.0f, 0.0f, 0.0f, 0.72f);
            overlay.style.display = DisplayStyle.None;

            VisualElement card = new VisualElement();
            card.style.width = 440.0f;
            card.style.paddingTop = 14.0f;
            card.style.paddingRight = 14.0f;
            card.style.paddingBottom = 14.0f;
            card.style.paddingLeft = 14.0f;
            card.style.backgroundColor = new Color(0.16f, 0.16f, 0.16f, 1.0f);
            card.style.borderTopWidth = 1.0f;
            card.style.borderRightWidth = 1.0f;
            card.style.borderBottomWidth = 1.0f;
            card.style.borderLeftWidth = 1.0f;
            Color borderColor = new Color(0.36f, 0.36f, 0.36f, 1.0f);
            card.style.borderTopColor = borderColor;
            card.style.borderRightColor = borderColor;
            card.style.borderBottomColor = borderColor;
            card.style.borderLeftColor = borderColor;
            overlay.Add(card);

            titleLabel = new Label();
            titleLabel.style.fontSize = 17.0f;
            titleLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            titleLabel.style.marginBottom = 10.0f;
            card.Add(titleLabel);

            messageLabel = new Label();
            messageLabel.style.whiteSpace = WhiteSpace.Normal;
            messageLabel.style.marginBottom = 14.0f;
            card.Add(messageLabel);

            VisualElement buttonRow = new VisualElement();
            buttonRow.style.flexDirection = FlexDirection.Row;
            buttonRow.style.justifyContent = Justify.FlexEnd;
            card.Add(buttonRow);

            Button cancelButton = new Button(TryCancelAsAction);
            cancelButton.text = "Cancel";
            cancelButton.style.height = 26.0f;
            cancelButton.style.minWidth = 82.0f;
            buttonRow.Add(cancelButton);

            confirmButton = new Button(Confirm);
            confirmButton.style.height = 26.0f;
            confirmButton.style.minWidth = 82.0f;
            buttonRow.Add(confirmButton);

            parent.Add(overlay);
        }

        /// <summary>
        /// Shows the dialog. Exactly one of the callbacks runs when the user answers.
        /// </summary>
        public void Show(string title, string message, string confirmLabel, Action onConfirm, Action onCancel)
        {
            Debug.Assert(!IsOpen, "ConfirmationDialog is already open.");
            Debug.Assert(onConfirm != null, "ConfirmationDialog requires a confirm action.");
            Debug.Assert(onCancel != null, "ConfirmationDialog requires a cancel action.");
            titleLabel.text = title;
            messageLabel.text = message;
            confirmButton.text = confirmLabel;
            pendingConfirm = onConfirm;
            pendingCancel = onCancel;
            overlay.style.display = DisplayStyle.Flex;
            overlay.BringToFront();
        }

        /// <summary>
        /// Cancels the dialog if it is open. Returns true when it was open.
        /// </summary>
        public bool TryCancel()
        {
            if (!IsOpen)
            {
                return false;
            }

            Action cancel = pendingCancel;
            Close();
            cancel();
            return true;
        }

        private void TryCancelAsAction()
        {
            TryCancel();
        }

        private void Confirm()
        {
            Debug.Assert(IsOpen, "ConfirmationDialog confirmed while closed.");
            Action confirm = pendingConfirm;
            Close();
            confirm();
        }

        private void Close()
        {
            overlay.style.display = DisplayStyle.None;
            pendingConfirm = null;
            pendingCancel = null;
        }
    }
}
