using System;
using System.ComponentModel;
using System.Globalization;

using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Presentation;

internal sealed partial class QueuePresentation(SessionTaskState owner, QueuedInput input, int index) : INotifyPropertyChanged
{
    internal const string NoChange = "Choose a different mode.";
    public event PropertyChangedEventHandler? PropertyChanged;
    internal SessionTaskState Owner { get; } = owner;
    internal QueuedInput Input { get; } = input;
    private InputDelivery? Edit { get; set; } = owner.EditedDelivery(input.Id);
    public bool CanCancel { get; private set; } = input.IsSupported && owner.CanManageQueue;
    public bool Supported => Input.IsSupported;
    public bool Unsupported => !Supported;
    public bool HasFiles => Input.FileNames.Count > 0;
    public string FileCount => Input.FileNames.Count.ToString(CultureInfo.CurrentCulture);
    public string Prompt => !string.IsNullOrWhiteSpace(Input.Text) ? Input.Text
        : HasFiles ? "Attachments only" : Supported ? "Empty prompt" : "Unsupported input";
    public string Mode => Unsupported ? "Unsupported" : Edit is { } edit ? Input.Delivery + " → " + edit : Input.Delivery.ToString();
    public string AccessibleName => $"Queued input {index + 1}, {Mode}. {Preview}" + (HasFiles ? $", {FileCount} attached" : "") +
        (Edit.HasValue ? ". Unsaved change." : "");
    public string CancelName => $"Cancel queued input {index + 1}, {Preview}";
    public override string ToString() => AccessibleName;

    internal void Refresh()
    {
        InputDelivery? edit = Owner.EditedDelivery(Input.Id);
        if (Edit != edit)
        {
            Edit = edit;
            PropertyChanged?.Invoke(this, new(nameof(Mode)));
            PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
        }
        bool enabled = Supported && Owner.CanManageQueue;
        if (CanCancel != enabled)
        {
            CanCancel = enabled;
            PropertyChanged?.Invoke(this, new(nameof(CanCancel)));
        }
    }

    public string Preview
    {
        get
        {
            string text = Prompt;
            if (text.Length > 128)
            {
                int end = char.IsHighSurrogate(text[127]) ? 127 : 128;
                text = text[..end] + "…";
            }
            return text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }
}
