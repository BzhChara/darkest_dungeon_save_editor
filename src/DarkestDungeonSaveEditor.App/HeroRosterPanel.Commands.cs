using System.Windows;
using System.Windows.Controls;
using DarkestDungeonSaveEditor.Core;

namespace DarkestDungeonSaveEditor.App;

internal sealed record RosterCommand(RecruitedHero Hero, RosterAction Action, RosterQuirk? Original = null,
    bool Disease = false, string? Focus = null, bool Clear = false)
{
    public bool OpensDialog => Action is RosterAction.Add or RosterAction.Replace ||
                               (Action == RosterAction.Personal && !Clear);
}

public partial class HeroRosterPanel
{
    private ContextMenu TraitMenu(RecruitedHero hero, bool disease, RosterQuirk? trait = null)
    {
        var menu = NewMenu(hero);
        if (trait is null)
        {
            Add(menu, disease ? "Roster_AddDisease" : "Roster_AddQuirk", MapMenuIcon.Add,
                new(hero, RosterAction.Add, Disease: disease));
            return menu;
        }
        Add(menu, disease ? "Roster_ReplaceDisease" : "Roster_ReplaceQuirk", MapMenuIcon.Replace,
            new(hero, RosterAction.Replace, trait, disease));
        Add(menu, disease ? "Roster_RemoveDisease" : "Roster_RemoveQuirk", MapMenuIcon.Remove,
            new(hero, RosterAction.Remove, trait, disease));
        if (!disease && trait.Positive is bool positive)
        {
            var label = positive ? trait.Locked ? "Roster_Unlock" : "Roster_Lock"
                : trait.Locked ? "Roster_Weaken" : "Roster_Reinforce";
            Add(menu, label, trait.Locked ? MapMenuIcon.Remove : MapMenuIcon.Add,
                new(hero, trait.Locked ? RosterAction.Unlock : RosterAction.Lock, trait));
        }
        return menu;
    }

    private ContextMenu PersonalMenu(RecruitedHero hero, string? key)
    {
        var menu = NewMenu(hero);
        Add(menu, "Roster_EditStats", MapMenuIcon.Replace, new(hero, RosterAction.Personal, Focus: key));
        Add(menu, key is null ? "Roster_ClearAll" : "Roster_ClearStat", MapMenuIcon.Remove,
            new(hero, RosterAction.Personal, Focus: key, Clear: true),
            RosterPresentation.ForCell(key).Any(s => hero.Personal.ContainsKey(s.Key)));
        return menu;
    }

    private ContextMenu NewMenu(RecruitedHero hero)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("BattleMapContextMenuStyle") };
        menu.Opened += (_, _) =>
        {
            if (!ReferenceEquals(hero, SelectedHero) || CanEdit?.Invoke() != true) menu.IsOpen = false;
        };
        return menu;
    }

    private void Add(ContextMenu menu, string label, MapMenuIcon icon, RosterCommand command, bool enabled = true)
    {
        var item = new MenuItem
        {
            Style = (Style)FindResource("BattleMapMenuItemStyle"), Header = EditorText.Get(label),
            Icon = MapMenuIcons.Create(icon), IsEnabled = enabled
        };
        item.Click += async (_, _) =>
        {
            if (ReferenceEquals(command.Hero, SelectedHero) && CanEdit?.Invoke() == true && EditRequested is { } edit)
                await edit(command);
        };
        menu.Items.Add(item);
    }
}
