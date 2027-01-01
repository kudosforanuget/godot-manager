using Godot;
using System;

namespace GodotManager.Library.UI;

[GlobalClass, Tool, SceneTree(root: "Nodes")]
public partial class ListView : Control
{
    #region Signals
    #endregion
    
    #region Editor Properties
    [Notify, Export] public int ColumnCount { get; set; }
    #endregion
    
    #region Private Variables
    
    #endregion
    
    
    #region Godot Overrides
    [GodotOverride]
    public void OnReady()
    {
        
    }

    public override partial void _Ready();
    #endregion
    
    #region Public Functions

    public void Clear()
    {
        foreach (var item in ItemContainer.GetChildren())
        {
            // Detach immediately: QueueFree alone would keep the row (including
            // the tscn prototype) on screen until the end of the frame.
            ItemContainer.RemoveChild(item);
            item.QueueFree();
        }
    }

    /// <summary>
    /// Appends a row to the list. Callers build the row themselves (e.g. via
    /// ProjectLineItem.Instantiate).
    /// </summary>
    public void AddItem(Control item)
    {
        ItemContainer.AddChild(item);
    }
    #endregion
}
