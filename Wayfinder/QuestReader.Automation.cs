using Lumina.Excel.Sheets;

namespace Wayfinder;

internal static class WeaponQuests
{
    // CN journal genres are stable across jobs. The original relics are
    // filed under each job and share the same introductory prerequisite.
    // Bozja's storyline and weapons share a genre, so use only its weapon
    // chapters, including the recalibration quest filed under genre zero.
    internal static bool Includes(Quest row)
    {
        if(row.JournalGenre.RowId is 86 or 88 or 89 or 92 || row.RowId==66241) return true;
        if(row.RowId is >=69380 and <=69381 or >=69505 and <=69507 or
            >=69573 and <=69577 or >=69632 and <=69637) return true;
        if(row.JournalGenre.RowId is 0 or 113 or 116 &&
           row.Id.ToString().StartsWith("JobRel",StringComparison.Ordinal)) return true;
        return row.PreviousQuest.Any(link=>link.RowId==66241);
    }
}

internal sealed unsafe partial class QuestReader
{
    private readonly Dictionary<uint,bool> weaponTasks=[];
    internal bool IsWeaponTask(uint id)
    {
        if(id is <=0x10000 or >0x1ffff) return false;
        if(weaponTasks.TryGetValue(id,out var result)) return result;
        if(data.GetExcelSheet<Quest>().GetRowOrDefault(id) is not {} row) return false;
        return weaponTasks[id]=WeaponQuests.Includes(row);
    }
}
