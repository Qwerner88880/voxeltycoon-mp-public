using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Части хоста, вынесенные из ModEntry: когда они забывают свои данные и решения без игры.
internal static partial class SessionResetTests
{
    private static void CheckHostPieces()
    {
        CheckSaveRequestLifetime();
        CheckJoinAttemptClose();
        CheckDisconnectWaiting();
    }

    private static object StateOf(System.Type owner)
    {
        object holder = owner.GetField("World", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        return CurrentOf(holder);
    }

    private static T FieldOfState<T>(System.Type owner, string name)
    {
        object state = StateOf(owner);
        return (T)state.GetType().GetField(name).GetValue(state);
    }

    private static void CheckSaveRequestLifetime()
    {
        System.Type owner = typeof(SaveRequests);
        WorldData.EndSession();
        FieldOfState<IDictionary>(owner, "RequestAt")[7] = (1f, 2f);
        FieldOfState<HashSet<int>>(owner, "DialogOpenFor").Add(7);
        FieldOfState<IDictionary>(owner, "Queue")[7] = new Queue<bool>();
        FieldOfState<IDictionary>(owner, "DialogFreshCopy")[7] = true;

        SaveRequests.OnNewWorld();
        Check("HOST: new world forgets save throttle, queue and dialog kind",
            FieldOfState<IDictionary>(owner, "RequestAt").Count == 0
            && FieldOfState<IDictionary>(owner, "Queue").Count == 0
            && FieldOfState<IDictionary>(owner, "DialogFreshCopy").Count == 0);
        Check("HOST: new world keeps the mark of the dialog still on screen",
            FieldOfState<HashSet<int>>(owner, "DialogOpenFor").Contains(7));

        FieldOfState<IDictionary>(owner, "Queue")[7] = new Queue<bool>();
        SaveRequests.ForgetPeer(7);
        Check("HOST: a gone guest leaves no queued save requests",
            FieldOfState<IDictionary>(owner, "Queue").Count == 0);

        FieldOfState<IDictionary>(typeof(JoinRequests), "ShownAt")[5UL] = 1f;
        WorldData.EndSession();
        Check("HOST: session end forgets the open-dialog mark",
            FieldOfState<HashSet<int>>(owner, "DialogOpenFor").Count == 0);
        Check("HOST: session end forgets join request throttle",
            FieldOfState<IDictionary>(typeof(JoinRequests), "ShownAt").Count == 0);
    }

    private static void CheckJoinAttemptClose()
    {
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(88101, "a", "join-close-a");
        HostPeerRegistry.Open(88102, "b", "join-close-b");
        Check("HOST: a finished join keeps the pause while another guest loads",
            !JoinPause.CloseJoinAttempt(88101, success: true));
        Check("HOST: a guest kept for recovery still counts as not ready",
            !JoinPause.CloseJoinAttempt(88101, success: false, keepForRecovery: true));
        Check("HOST: a failed join is removed, the other one holds the pause",
            !JoinPause.CloseJoinAttempt(88101, success: false) && HostPeerRegistry.Find(88101) == null);
        Check("HOST: the last failed join releases the pause",
            JoinPause.CloseJoinAttempt(88102, success: false));
        HostPeerRegistry.Clear();
    }

    private static void CheckDisconnectWaiting()
    {
        var pause = new DisconnectPause();
        var waiting = (Dictionary<string, string>)typeof(DisconnectPause)
            .GetField("_disconnectWaiting", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pause);
        waiting["g:one"] = "One";
        waiting["g:two"] = "Two";
        pause.StopWaitingFor("g:one");
        Check("HOST: the pause still waits for the second lost player",
            !pause.IsWaitingFor("g:one") && pause.IsWaitingFor("g:two"));
        WorldData.EndSession();
        Check("HOST: session end alone does not forget lost players (EndHosting releases them)",
            pause.IsWaitingFor("g:two"));
    }
}
