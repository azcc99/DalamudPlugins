// Lowers a character's drawn model (not its real position) so the lower foot can reach the ground.
// GNU AGPL v3 or later.
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace TerrainFeet;

internal sealed class DropState
{
    public ulong Id;
    public float IkDrop;                 // metres, <= 0, set by the solver
    public float Base, Written;
    public float X => 0f;                // hook point for step smoothing, unused here
    public float Applied => Written - Base;
}

internal sealed unsafe class BodyDrop
{
    private readonly Dictionary<nint, DropState> states = new();

    public DropState Ensure(GameObject* o)
    {
        ulong id = o->GetGameObjectId();
        if (!states.TryGetValue((nint)o, out var s) || s.Id != id)
            states[(nint)o] = s = new DropState { Id = id, Base = o->DrawOffset.Y, Written = o->DrawOffset.Y };
        return s;
    }

    /// <summary>Once a frame, on the framework thread.</summary>
    public void Apply() => Walk(false);

    public void Release() { Walk(true); states.Clear(); }

    private void Walk(bool restore)
    {
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        foreach (var p in mgr->Objects.IndexSorted)
        {
            var o = p.Value;
            if (o == null || !states.TryGetValue((nint)o, out var s) || s.Id != (ulong)o->GetGameObjectId()) continue;
            var cur = o->DrawOffset;
            // The game changed the offset itself (mount, emote): that is the new base.
            if (MathF.Abs(cur.Y - s.Written) > 1e-4f) s.Base = s.Written = cur.Y;
            var want = restore ? s.Base : s.Base + s.IkDrop;
            if (MathF.Abs(want - cur.Y) <= 1e-4f) continue;
            o->SetDrawOffset(cur.X, want, cur.Z);
            s.Written = want;
        }
    }
}
