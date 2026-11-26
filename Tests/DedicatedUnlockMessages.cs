using System;
using System.Reflection;
using HarmonyLib;

namespace CraftFrom.Tests;

// Unlock summaries resolve Player.m_localPlayer on a later HUD update. A dedicated
// fixture can release its temporary player first. Preserve the original pending messages.
internal sealed class DedicatedUnlockMessages : IDisposable
{
    private readonly MessageHud hud;
    private readonly FieldInfo queue;
    private readonly FieldInfo count;
    private readonly object previousQueue;
    private readonly object previousCount;
    private readonly bool previousEnabled;

    internal DedicatedUnlockMessages()
    {
        if (!ZNet.instance.IsDedicated() || Player.m_localPlayer || !MessageHud.instance) return;
        hud = MessageHud.instance;
        queue = AccessTools.DeclaredField(typeof(MessageHud), "m_unlockMsgQueue") ?? throw new MissingFieldException("MessageHud.m_unlockMsgQueue");
        count = AccessTools.DeclaredField(typeof(MessageHud), "m_unlockMsgCount") ?? throw new MissingFieldException("MessageHud.m_unlockMsgCount");
        previousQueue = queue.GetValue(hud);
        previousCount = count.GetValue(hud);
        previousEnabled = hud.enabled;
        queue.SetValue(hud, Activator.CreateInstance(queue.FieldType));
        hud.ClearUnlockQueue();
        hud.enabled = false;
    }

    public void Dispose()
    {
        if (!hud) return;
        queue.SetValue(hud, previousQueue);
        count.SetValue(hud, previousCount);
        hud.enabled = previousEnabled;
    }
}
