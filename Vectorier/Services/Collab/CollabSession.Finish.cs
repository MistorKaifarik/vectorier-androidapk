using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vectorier.Services.Localization;
using Vectorier.ViewModels.Editor;

namespace Vectorier.Services.Collab;

public sealed partial class CollabSession
{
    private bool _finishing;
    private long _finishId;
    private long? _finishSequence;
    private long _pausedFor;
    private long? _verifiedSequence;
    private static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(30);

    private async Task<bool> SaveBeforeStoppingAsync()
    {
        var editor = Editor!;
        var peers = _peers.Values.Where(p => p.State == PeerState.Active).ToArray();
        long id = ++_finishId;
        editor.StatusText = Loc.T("Waiting for everyone's final edits…");

        bool Connected() => peers.All(p => p.Connection.IsOpen && _peers.GetValueOrDefault(p.Id) == p);

        // A reply follows the participant's last edits on the same ordered connection.
        async Task<bool> ConfirmAsync(FinishMsg message)
        {
            _finishSequence = message.Sequence;
            foreach (var peer in peers)
            {
                peer.FinishReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
                peer.Connection.Send(message);
            }
            try
            {
                var replies = await Task.WhenAll(peers.Select(p => p.FinishReply!.Task)).WaitAsync(FinishTimeout);
                return replies.All(ok => ok) && Connected();
            }
            catch (TimeoutException)
            {
                return false;
            }
            finally
            {
                foreach (var peer in peers)
                    peer.FinishReply = null;
            }
        }

        if (!await FinishLocalEditsAsync(editor) || !Connected() || !await ConfirmAsync(new FinishMsg(id)))
            return false;

        // Every editor must have received the same final revision before we save it.
        editor.CommitPending();
        LevelSync!.Flush(includeSettings: true);
        long sequence = _sequence;
        var revision = new FinishMsg(id, sequence, LevelSync.Checksum());
        if (!await ConfirmAsync(revision) || _sequence != sequence || _files?.IsBusy == true || !await editor.SaveAsync())
            return false;

        // A delayed edit can still finish while the host is writing. Confirm the saved revision again.
        if (!Connected() || _sequence != sequence || editor.IsDirty || !await ConfirmAsync(revision))
            return false;
        LevelSync.Flush(includeSettings: true);
        return !editor.Dynamics.HasDrafts && Connected() && _sequence == sequence && !editor.IsDirty && _files?.IsBusy != true;
    }

    private async Task<bool> FinishLocalEditsAsync(EditorViewModel editor, long request = 0)
    {
        long until = Environment.TickCount64 + (long)FinishTimeout.TotalMilliseconds;
        while (Editor == editor && _pausedFor == request && Environment.TickCount64 < until)
        {
            if (IsParticipant && _connection?.IsOpen != true)
                return false;
            if (!editor.IsInGesture && !editor.IsLoading && !editor.IsSavingLevel && DialogService.OpenDialogs.Count == 0)
            {
                if (!editor.CollabPaused)
                {
                    editor.CollabPaused = true;
                    // Let focused controls commit their last value.
                    await Task.Yield();
                    continue;
                }
                if (_files?.IsBusy != true && (IsHost || (!_resyncing && _pending.Count == 0)))
                {
                    editor.CommitPending();
                    LevelSync!.Flush(includeSettings: true);
                    if (editor.Dynamics.HasDrafts)
                        return false;
                    if (_pending.Count == 0)
                        return IsHost || _connection?.IsOpen == true;
                }
            }
            await Task.Delay(50);
        }
        return false;
    }

    private async Task ConfirmFinishAsync(FinishMsg message)
    {
        var editor = Editor;
        if (editor == null || !IsParticipant)
            return;
        bool ready = false;
        try
        {
            if (message.Sequence == null && !_finishing && _pausedFor == 0)
            {
                _pausedFor = message.Id;
                editor.StatusText = Loc.T("The host is saving. Finish your current edit.");
                ready = await FinishLocalEditsAsync(editor, message.Id);
                if (Editor != editor || _pausedFor != message.Id)
                    return;
            }
            else if (message.Sequence != null && _pausedFor == message.Id && editor.CollabPaused)
            {
                editor.CommitPending();
                LevelSync!.Flush(includeSettings: true);
                if (!editor.Dynamics.HasDrafts && !_resyncing && _pending.Count == 0 && _files?.IsBusy != true &&
                    !editor.IsInGesture && !editor.IsLoading && !editor.IsSavingLevel && DialogService.OpenDialogs.Count == 0)
                {
                    ready = message.Sequence == _sequence && LevelSync.Checksum() == message.Checksum;
                    if (ready)
                        _verifiedSequence = _sequence;
                    else if (message.Sequence >= _sequence)
                        RequestResync();
                }
            }
        }
        catch (Exception ex)
        {
            Notice?.Invoke(Loc.F("Live Collaboration: {0}", ex.Message));
        }
        if (Editor == editor)
            SendToHost(new FinishReplyMsg(message.Id, _nextBatch, message.Sequence, ready));
    }

    private bool HasVerifiedFinish()
    {
        if (_verifiedSequence != _sequence || _pending.Count != 0 || _resyncing || _files?.IsBusy == true ||
            Editor is not { CollabPaused: true, IsInGesture: false, IsSavingLevel: false })
            return false;

        // A local change since the final reply invalidates the confirmation, even after the socket closed.
        try
        {
            LevelSync!.Flush(includeSettings: true);
            return !Editor.Dynamics.HasDrafts && _verifiedSequence == _sequence;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
    }

    private void ResumeEditing()
    {
        _pausedFor = 0;
        _verifiedSequence = null;
        if (Editor != null)
        {
            Editor.CollabPaused = false;
            Editor.StatusText = Editor.Dynamics.HasDrafts
                ? Loc.T("Use Add Trigger or discard local animation changes before ending Live Collaboration.")
                : Loc.T("Editing resumed.");
        }
    }
}
