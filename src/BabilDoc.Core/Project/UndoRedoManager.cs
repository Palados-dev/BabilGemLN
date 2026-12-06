namespace BabilDoc.Core.Project;

using System;
using System.Collections.Generic;

/// <summary>
/// Reversible editing operation pushed onto the studio history stack.
/// </summary>
public interface IUndoableAction
{
    string Description { get; }
    void Execute();
    void Undo();
}

/// <summary>
/// Delegate-backed undoable action for concise, composable studio edits.
/// </summary>
public sealed class DelegateUndoableAction : IUndoableAction
{
    private readonly Action _doAction;
    private readonly Action _undoAction;

    public string Description { get; }

    public DelegateUndoableAction(string description, Action doAction, Action undoAction)
    {
        Description = description;
        _doAction = doAction ?? throw new ArgumentNullException(nameof(doAction));
        _undoAction = undoAction ?? throw new ArgumentNullException(nameof(undoAction));
    }

    public void Execute() => _doAction();
    public void Undo() => _undoAction();
}

/// <summary>
/// Manages unlimited Ctrl+Z / Ctrl+Y undo/redo command history for non-destructive document editing.
/// </summary>
public sealed class UndoRedoManager
{
    private readonly Stack<IUndoableAction> _undoStack = new();
    private readonly Stack<IUndoableAction> _redoStack = new();
    private readonly int _maxDepth;

    public event Action? HistoryChanged;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public string? NextUndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Description : null;
    public string? NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : null;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;

    public UndoRedoManager(int maxDepth = 150)
    {
        _maxDepth = Math.Max(10, maxDepth);
    }

    public void Execute(IUndoableAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action.Execute();
        _undoStack.Push(action);
        _redoStack.Clear();

        if (_undoStack.Count > _maxDepth)
        {
            var trimmed = new List<IUndoableAction>(_undoStack);
            trimmed.Reverse();
            trimmed.RemoveAt(0);
            _undoStack.Clear();
            foreach (var item in trimmed)
            {
                _undoStack.Push(item);
            }
        }

        HistoryChanged?.Invoke();
    }

    public bool Undo()
    {
        if (_undoStack.Count == 0)
        {
            return false;
        }

        var action = _undoStack.Pop();
        action.Undo();
        _redoStack.Push(action);
        HistoryChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0)
        {
            return false;
        }

        var action = _redoStack.Pop();
        action.Execute();
        _undoStack.Push(action);
        HistoryChanged?.Invoke();
        return true;
    }

    public void Clear()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        HistoryChanged?.Invoke();
    }
}
