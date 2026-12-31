using System;
using System.Collections.Generic;

namespace Lwsmf.Core;

public sealed partial class GameSession
{
    private SavedDialogue? CaptureDialogue(bool messageWait, bool choiceWait)
    {
        if (choiceWait)
        {
            // The host owns the reply between closing the prompt and the next VM poll.
            var reply = _vm.PendingChoiceReply;
            if (reply is { IsCancel: false } || _vm.IsWaitingForChoice())
            {
                return new SavedDialogue
                {
                    Message = _messageOpen && _view.HasMessage ? _view.MessageText : "",
                    Choices = new List<string>(_vm.GetCurrentChoices()),
                    AllowCancel = ChoiceAllowsCancel,
                    PendingChoiceIndex = reply?.Index
                };
            }
        }
        return messageWait && _view.HasMessage ? new SavedDialogue { Message = _view.MessageText } : null;
    }

    private void RestoreLoadedDialogue(SaveState state)
    {
        bool messageWait = false;
        bool choiceWait = false;
        foreach (var instance in _vm.Vm.Instances)
        {
            if (instance.Wait.Kind == WaitStateKind.Message) messageWait = true;
            else if (instance.Wait.Kind == WaitStateKind.Choice) choiceWait = true;
        }

        var dialogue = state.Dialogue;
        if (choiceWait && dialogue?.Choices.Count > 0)
        {
            var choices = dialogue.Choices.ToArray();
            if (dialogue.PendingChoiceIndex is int index)
                _vm.RestoreChoiceReply(index, choices);
            else
                _vm.RestoreDialogue(dialogue.Message, choices, dialogue.AllowCancel);
            return;
        }
        if (messageWait && !string.IsNullOrEmpty(dialogue?.Message))
            _vm.RestoreDialogue(dialogue.Message, Array.Empty<string>());
        // A cancelled choice or a legacy wait without labels has no prompt to answer.
        if (choiceWait) _vm.CancelChoice();
    }
}
