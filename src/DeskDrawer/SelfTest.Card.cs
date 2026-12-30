using System.IO;

namespace DeskDrawer;

public static partial class SelfTest
{
    private sealed class Held(Action closed) : IDisposable { public void Dispose() => closed(); }

    /// Card-only eject, with stand-ins: no drive is touched.
    private static void CardEjectTest(Action<string, bool, string> check)
    {
        check("card eject: a reader's slots are told from a stick and a disk", Eject.IsCardReader(true, true, 2, "MassStorageClass") && !Eject.IsCardReader(true, true, 1, "Acme Stick")
            && Eject.IsCardReader(true, true, 1, "Generic SD/MMC") && !Eject.IsCardReader(false, true, 2, "Card Reader box"), "");
        string block = Path.Combine(Path.GetTempPath(), "dd-cardread.bin"); File.WriteAllBytes(block, new byte[65536]);
        int read = CardSlots.ReadError(block, 65536), missing = CardSlots.ReadError(block + ".none", 0); File.Delete(block);
        check("card read: a real read past the cache works, and what can't be opened counts as unknown", read == 0 && missing == 0, $"{read} {missing}");
        check("card read: a reader that says the card is gone hides it, a card it can't make sense of stays", CardSlots.Empty(21) && CardSlots.Empty(34) && CardSlots.Empty(1117)
            && !CardSlots.Empty(5) && !CardSlots.Empty(23) && !CardSlots.Empty(995) && !CardSlots.Empty(1005), "");
        check("card eject: on other PCs too, built-in slots and one-slot readers are cards, sticks are not", Eject.IsCardReader(true, false, 1, "SD32G")
            && Eject.IsCardReader(true, true, 1, "Generic STORAGE DEVICE\nUSB2.0 Card Reader") && !Eject.IsCardReader(true, true, 1, "Generic STORAGE DEVICE\nUSB Mass Storage") && !Eject.IsCardReader(false, true, 1, "Big Stick"), "");

        string did = ""; int busy = 0; bool ejects = true;
        IDisposable? Lock(string r) { did += "L" + r[0]; if (r[0] == 'E' && busy > 0) { busy--; return null; } return new Held(() => did += "C" + r[0]); }
        bool Run(params string[] roots) { did = ""; return Eject.Release(roots, Lock, _ => { did += "M"; return true; }, _ => { did += "J"; return ejects; }, () => did += "."); }
        bool ok = Run(@"D:\", @"E:\"); check("card eject: everything is written out before the card is let go", ok && did == "LDLEMMJCDCE", did);
        busy = 2; ok = Run(@"E:\"); check("card eject: waits a little for whoever is still letting go", ok && did == "LE.LE.LEMJCE", did);
        busy = 1000; ok = Run(@"D:\", @"E:\"); check("card eject: a card in use stays mounted and is not reported safe", !ok && !did.Contains('M') && !did.Contains('J') && did.EndsWith("CD"), did);
        busy = 0; ejects = false; check("card eject: a reader that refuses is not reported safe", !Run(@"D:\"), did);

        var (ask, removable) = (CardSlots.Ask, CardSlots.IsRemovable);
        try
        {
            // only Q:\ is a stand-in: the window behind re-reads the real drives meanwhile, and asking those is not asking the released slot
            const string root = @"Q:\"; int asked = 0; var hold = new ManualResetEventSlim(true);
            CardSlots.IsRemovable = r => r == root || removable(r);
            CardSlots.Ask = r => { if (r != root) return ask(r); Interlocked.Increment(ref asked); hold.Wait(3000); return 0; };
            bool Wait(Func<bool> done) { for (int i = 0; i < 200 && !done(); i++) Thread.Sleep(10); return done(); }
            CardSlots.Check(root); bool there = Wait(() => CardSlots.Listed(root));
            CardSlots.Ejected(root); CardSlots.Check(root); Thread.Sleep(100);
            check("card eject: the released slot leaves the list at once and is not looked into again", there && !CardSlots.Listed(root) && asked == 1, $"asked {asked}");
            CardSlots.Moved(1u << 16, arrived: true); CardSlots.Check(root);
            check("card eject: putting a card in brings the slot back", Wait(() => CardSlots.Listed(root)), "");
            CardSlots.Moved(1u << 16, arrived: false);
            check("card eject: a card taken out leaves at once", !CardSlots.Listed(root), "");
            // Windows announces something mid-eject: a second question is queued behind one still waiting. It must not be put to the released slot
            CardSlots.Moved(1u << 16, arrived: true); hold.Reset(); int before = asked;
            CardSlots.Check(root); Wait(() => asked > before); CardSlots.Check(root); CardSlots.Ejected(root); hold.Set(); Thread.Sleep(200);
            check("card eject: a question queued before the release is not asked after it", asked == before + 1 && !CardSlots.Listed(root), $"asked {asked - before}");
        }
        finally { (CardSlots.Ask, CardSlots.IsRemovable) = (ask, removable); }
    }
}
