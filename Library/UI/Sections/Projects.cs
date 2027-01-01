using Godot;
using System.Linq;
using Microsoft.EntityFrameworkCore;

namespace GodotManager.Library.UI.Sections;

[GlobalClass, Tool, SceneTree(root: "Nodes")]
public partial class Projects : PanelContainer
{
    public override partial void _Ready();

    [GodotOverride]
    public void OnReady()
    {
        CreateProject.Pressed += () =>
        {
            var dlg = NewProject.Instantiate();
            MainWindow.GetInstance()!.AddChild(dlg);
            // Custom models cannot travel through Godot signals, so the dialog
            // emits a plain ProjectCreated event and the list is re-queried.
            dlg.ProjectCreated += Populate;
        };

        Populate();
    }

    public void Clear()
    {
        ProjectList.Clear();
    }

    /// <summary>
    /// Rebuilds the project list from the database, most recently created first.
    /// </summary>
    private void Populate()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        ProjectList.Clear();
        var projects = db.ProjectFiles
            .Include(p => p.EngineVersion)
            .ThenInclude(e => e.Release)
            .OrderByDescending(p => p.Id)
            .ToList();
        foreach (var project in projects)
            ProjectList.AddItem(ProjectLineItem.Instantiate(project));
    }
}
