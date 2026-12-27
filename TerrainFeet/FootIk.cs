// Derived from FFXIV Lightwarden FootIk.cs (C) 2026 hbyunjoe, GNU AGPL v3 or later.
// Modified 2026-12-26: collision-only ground; screen, model, cutscene and self-test code removed.
using System.Numerics;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using GameObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace TerrainFeet;

internal sealed unsafe class FootIk : IDisposable
{
    private delegate void AnimUpdateDelegate(nint a1, nint a2);
    private Hook<AnimUpdateDelegate>? hook;
    private bool tried;
    public string Status { get; private set; } = "Not started";
    public bool Failed { get; private set; }

    private const string AnimSig = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA";

    public const float StandSpeed = 0.3f, WalkSpeed = 1.0f;
    public const float RayAbove = 0.9f, RayLength = 1.6f;
    public const int MaxOthers = 10;
    public const float OthersRange = 20f;

    private volatile bool active;
    private bool others;
    private bool walking;
    private float skirtFollow = 0.7f;
    private long frame;
    private float frameDt = 1f / 60f;
    private int frameThread = -1;
    private long solvedFrame = -1;
    private int callsThisFrame;
    private GameObject* player;
    private bool playerAloft;

    public int Characters { get; private set; }
    public int Adjusting { get; private set; }
    public float LargestLift { get; private set; }
    public float LargestDrop { get; private set; }
    public int RaysLastFrame { get; private set; }
    public int CallsPerFrame { get; private set; }
    public bool OffThread { get; private set; }
    public int KeptOf { get; private set; }
    public int KeptOk { get; private set; }
    public float SkeletonGap { get; private set; }
    public long Solved { get; private set; }
    public int WalkingNow { get; private set; }
    private int walkingNow;
    internal float RollStrength;
    internal bool SoftKnee;
    internal bool Emotes;
    /// <summary>0..1: how much moving feet ignore single steps and stay near the game's animation.</summary>
    internal float MoveSmooth;
    internal float StopTime = 0.7f;     // seconds from walking to the standing pose
    internal float StandDrop = 0.5f;    // share of the body drop used when standing
    internal bool GPose;
    internal WorldGround? World;
    /// <summary>Where the followed characters stand this frame (what the model reader scans round).</summary>
    internal readonly List<Vector3> GroundPoints = new();

    private bool WorldReady => World != null && World.Ready;

    // The model's surface near the collision's; on flat ground small differences are ignored.
    private float SeenGround(float x, float z, float collision, Vector3 collisionNormal, float agree, out Vector3 normal)
    {
        normal = collisionNormal;
        if (World == null || !World.Ground(x, z, collision, out var h, out var wn) || MathF.Abs(h - collision) <= agree) return collision;
        normal = wn;
        return h;
    }

    private static float AgreeFor(float slope)
    {
        var t = Math.Clamp((MathF.Abs(slope) - 0.03f) / 0.05f, 0f, 1f);
        return float.IsFinite(t) ? 0.02f * (1f - t * t * (3f - 2f * t)) : 0f;
    }

    private static float SideOf(Vector3 normal, Vector3 heelToToe)
    {
        heelToToe.Y = 0f;
        var l = heelToToe.Length();
        return l > 1e-4f ? LegIk.SideRise(normal, LegIk.Right(heelToToe / l)) : 0f;
    }

    private readonly object gate = new();
    private readonly Dictionary<nint, Chara> chars = new();
    private readonly Dictionary<nint, (int Count, BoneMap? Map)> maps = new();
    private readonly List<(nint Key, float D2)> pick = new();
    private readonly HashSet<nint> want = new();
    private readonly List<nint> gone = new();
    private float largestLift, largestDrop, gap;
    private int adjusting;

    private sealed class BoneMap
    {
        public int Count;
        public readonly int[] Thigh = new int[2], Knee = new int[2], Foot = new int[2], Toe = new int[2];
        public readonly int[] SkirtF = { -1, -1 }, SkirtS = { -1, -1 };
        public float StandAnkle;
        public float LegLength;
        public float StandToe = float.NaN;
        public Vector3 Forward = Vector3.UnitZ;
    }

    private sealed class Chara
    {
        public uint EntityId;
        public ushort Index;
        public DropState? Steps;
        public readonly FootPlan Plan = new();
        public bool Eligible;
        public float SpeedWeight, Speed;
        public Vector3 LastPos;
        public bool HavePos;
        public readonly Vector3[] RayAt = new Vector3[5];
        public readonly float[] Ground = new float[5];
        public readonly Vector3[] Normal = { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY };
        public readonly int[] RayAge = new int[5];
        public readonly bool[] RayDone = new bool[5];
        public float SpanL, SpanR;
        public bool HaveRays;
        public Vector2 Vel;
        public Vector2 Grad;
        public float Moving;
        public float Settle;    // follows Moving up fast and down slowly
        public readonly Vector3[] PrevAt = new Vector3[5];
        public bool HavePrevAt;
        public readonly Vector3[] FootW = new Vector3[2];
        public readonly float[] FootSpeed = { float.NaN, float.NaN };
        public long FootWFrame = -10;
        public bool Wrote;
        public nint WrotePose;
        public int WroteBone;
        public Quaternion WroteRot;
        public long WroteFrame;
    }

    private bool EnsureHook(IGameInteropProvider interop, ISigScanner scanner)
    {
        if (hook != null) return true;
        if (tried) return false;
        tried = true;
        try
        {
            if (hkaPose.Addresses.AccessBoneModelSpace.Value == 0 || hkaPose.Addresses.GetSyncedPoseModelSpace.Value == 0
                || hkaPose.Addresses.GetSyncedPoseLocalSpace.Value == 0 || BGCollisionModule.Addresses.RaycastMaterialFilter.Value == 0
                || !scanner.TryScanText(AnimSig, out var at))
            { Status = "A game function wasn't found (a patch?): off."; return false; }
            hook = interop.HookFromAddress<AnimUpdateDelegate>(at, Detour);
            hook.Enable();
            Status = "Ready.";
            return true;
        }
        catch (Exception ex)
        {
            Status = "Not available: " + ex.Message;
            Plugin.Log.Error(ex, "Foot IK hook failed");
            return false;
        }
    }

    private void Fail(Exception ex)
    {
        if (Failed) return;
        Failed = true;
        active = false;
        Status = "Stopped after an error (see dalamud.log); off for this session.";
        Plugin.Log.Error(ex, "Foot IK: failed; off for this session.");
    }

    private static bool IsCharacterKind(GameObject* o)
    {
        var k = o->ObjectKind;
        return k == GameObjectKind.Pc || k == GameObjectKind.BattleNpc || k == GameObjectKind.EventNpc
            || k == GameObjectKind.Companion || k == GameObjectKind.Retainer;
    }

    private static bool NameIs(hkaBone* bones, int i, ReadOnlySpan<byte> name)
    {
        var p = (byte*)((nint)bones[i].Name.StringAndFlag & ~(nint)1);
        if (p == null) return false;
        for (var k = 0; k < name.Length; k++) if (p[k] != name[k]) return false;
        return p[name.Length] == 0;
    }

    private static readonly byte[][] SkirtNames = { "j_sk_f_a_l"u8.ToArray(), "j_sk_f_a_r"u8.ToArray(), "j_sk_s_a_l"u8.ToArray(), "j_sk_s_a_r"u8.ToArray() };

    private static readonly byte[][] LegNames =
    {
        "j_asi_a_l"u8.ToArray(), "j_asi_b_l"u8.ToArray(), "j_asi_d_l"u8.ToArray(), "j_asi_e_l"u8.ToArray(),
        "j_asi_a_r"u8.ToArray(), "j_asi_b_r"u8.ToArray(), "j_asi_d_r"u8.ToArray(), "j_asi_e_r"u8.ToArray(),
    };

    private BoneMap? MapOf(hkaSkeleton* sk)
    {
        var key = (nint)sk;
        var n = sk->Bones.Length;
        if (maps.TryGetValue(key, out var e) && e.Count == n)
        {
            if (e.Map == null) return null;
            if (n > 0 && NameIs(sk->Bones.Data, e.Map.Foot[0], LegNames[2])) return e.Map;
        }
        if (maps.Count > 256) maps.Clear();
        return Build();

        BoneMap? Build()
        {
            BoneMap? r = null;
            try
            {
                if (n < 8 || n > 4096 || sk->Bones.Data == null || sk->ParentIndices.Length != n || sk->ParentIndices.Data == null
                    || sk->ReferencePose.Length != n || sk->ReferencePose.Data == null) { maps[key] = (n, null); return null; }
                var idx = new int[8];
                for (var j = 0; j < 8; j++) idx[j] = -1;
                for (var i = 0; i < n; i++)
                    for (var j = 0; j < 8; j++)
                        if (idx[j] < 0 && NameIs(sk->Bones.Data, i, LegNames[j])) idx[j] = i;
                for (var j = 0; j < 8; j++) if (idx[j] < 0) { maps[key] = (n, null); return null; }
                var parents = sk->ParentIndices.Data;
                for (var f = 0; f < 2; f++)
                {
                    if (!IsAncestor(parents, n, idx[f * 4 + 0], idx[f * 4 + 1]) || !IsAncestor(parents, n, idx[f * 4 + 1], idx[f * 4 + 2])
                        || parents[idx[f * 4 + 3]] != idx[f * 4 + 2]) { maps[key] = (n, null); return null; }
                }
                var model = new (Vector3 P, Quaternion R, Vector3 S)[n];
                for (var i = 0; i < n; i++)
                {
                    var l = sk->ReferencePose.Data[i];
                    var lp = new Vector3(l.Translation.X, l.Translation.Y, l.Translation.Z);
                    var lr = new Quaternion(l.Rotation.X, l.Rotation.Y, l.Rotation.Z, l.Rotation.W);
                    var ls = new Vector3(l.Scale.X, l.Scale.Y, l.Scale.Z);
                    int p = parents[i];
                    if (p < 0 || p >= i) model[i] = (lp, lr, ls);
                    else
                    {
                        var (pp, pr, ps) = model[p];
                        model[i] = (pp + Vector3.Transform(lp * ps, pr), Quaternion.Normalize(pr * lr), ps * ls);
                    }
                }
                r = new BoneMap { Count = n };
                for (var f = 0; f < 2; f++)
                {
                    r.Thigh[f] = idx[f * 4 + 0]; r.Knee[f] = idx[f * 4 + 1]; r.Foot[f] = idx[f * 4 + 2]; r.Toe[f] = idx[f * 4 + 3];
                }
                for (var i = 0; i < n; i++)
                {
                    if (r.SkirtF[0] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[0])) r.SkirtF[0] = i;
                    else if (r.SkirtF[1] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[1])) r.SkirtF[1] = i;
                    else if (r.SkirtS[0] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[2])) r.SkirtS[0] = i;
                    else if (r.SkirtS[1] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[3])) r.SkirtS[1] = i;
                }
                for (var f = 0; f < 2; f++)
                {
                    if (r.SkirtF[f] >= 0 && (IsAncestor(parents, n, r.Thigh[0], r.SkirtF[f]) || IsAncestor(parents, n, r.Thigh[1], r.SkirtF[f]))) r.SkirtF[f] = -1;
                    if (r.SkirtS[f] >= 0 && (IsAncestor(parents, n, r.Thigh[0], r.SkirtS[f]) || IsAncestor(parents, n, r.Thigh[1], r.SkirtS[f]))) r.SkirtS[f] = -1;
                }
                var leg = 0f;
                var stand = 0f;
                for (var f = 0; f < 2; f++)
                {
                    leg += Vector3.Distance(model[r.Thigh[f]].P, model[r.Knee[f]].P) + Vector3.Distance(model[r.Knee[f]].P, model[r.Foot[f]].P);
                    stand += model[r.Foot[f]].P.Y;
                }
                r.LegLength = leg * 0.5f;
                r.StandAnkle = stand * 0.5f;
                r.StandToe = (model[r.Toe[0]].P.Y + model[r.Toe[1]].P.Y) * 0.5f;
                var fw = Vector3.Zero;
                for (var f = 0; f < 2; f++) fw += model[r.Toe[f]].P - model[r.Foot[f]].P;
                fw.Y = 0f;
                var fwOk = fw.Length() > 1e-4f && float.IsFinite(fw.X + fw.Z);
                if (fwOk) r.Forward = Vector3.Normalize(fw);
                if (!fwOk || !(r.LegLength > 0.05f) || !float.IsFinite(r.StandAnkle) || r.StandAnkle > 0.5f * r.LegLength) r = null;
            }
            catch { r = null; }
            maps[key] = (n, r);
            return r;
        }
    }

    private static bool IsAncestor(short* parents, int n, int a, int b)
    {
        for (int i = b, guard = 0; i >= 0 && i < n && guard < 64; i = parents[i], guard++)
            if (i == a) return true;
        return false;
    }

    private bool TryPose(GameObject* o, out RenderSkeleton* skel, out hkaPose* pose, out BoneMap? map, out CharacterBase* cb)
    {
        skel = null; pose = null; map = null; cb = null;
        var d = o->DrawObject;
        if (d == null || d->Object.GetObjectType() != SceneObjectType.CharacterBase) return false;
        cb = (CharacterBase*)d;
        if (cb->GetModelType() != CharacterBase.ModelType.Human) return false;
        skel = cb->Skeleton;
        if (skel == null || skel->PartialSkeletonCount < 1 || skel->PartialSkeletons == null) return false;
        pose = skel->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null) return false;
        map = MapOf(pose->Skeleton);
        if (map == null) return false;
        if (pose->ModelPose.Data == null || pose->ModelPose.Length < map.Count || pose->LocalPose.Length < map.Count) return false;
        return true;
    }

    private static Vector3 V(in FFXIVClientStructs.Havok.Common.Base.Math.Vector.hkVector4f v) => new(v.X, v.Y, v.Z);
    private static Vector3 N(in FFXIVClientStructs.FFXIV.Common.Math.Vector3 v) => new(v.X, v.Y, v.Z);
    private static Quaternion N(in FFXIVClientStructs.FFXIV.Common.Math.Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Quaternion Q(in FFXIVClientStructs.Havok.Common.Base.Math.Quaternion.hkQuaternionf q) => new(q.X, q.Y, q.Z, q.W);

    private static void SetRot(hkQsTransformf* t, Quaternion q)
    {
        q = Quaternion.Normalize(q);
        t->Rotation.X = q.X; t->Rotation.Y = q.Y; t->Rotation.Z = q.Z; t->Rotation.W = q.W;
    }

    private static Vector3 ToWorld(RenderSkeleton* s, Vector3 p) => N(s->Transform.Position) + Vector3.Transform(p * N(s->Transform.Scale), N(s->Transform.Rotation));

    private static bool Standing(hkaPose* pose, BoneMap map)
    {
        var d = pose->ModelPose.Data;
        if (!(map.LegLength > 1e-3f)) return false;
        for (var f = 0; f < 2; f++)
        {
            var hip = d[map.Thigh[f]].Translation.Y;
            var ankle = d[map.Foot[f]].Translation.Y;
            if (!float.IsFinite(hip + ankle)) return false;
            if (hip - ankle < StandingHip * map.LegLength || MathF.Abs(ankle - map.StandAnkle) > StandingAnkle * map.LegLength) return false;
        }
        return true;
    }
    public const float StandingHip = 0.78f, StandingAnkle = 0.12f;

    private static float Ray(float x, float bodyY, float z) => Ray(x, bodyY, z, out _);
    private static float Ray(float x, float bodyY, float z, out Vector3 normal)
    {
        normal = Vector3.UnitY;
        var o = new Vector3(x, bodyY + RayAbove, z);
        if (BGCollisionModule.RaycastMaterialFilter(o, new Vector3(0f, -1f, 0f), out var hit, RayLength) && float.IsFinite(hit.Point.Y))
        {
            Vector3 n = hit.Normal;
            if (float.IsFinite(n.X + n.Y + n.Z) && n.Y > 0.5f) normal = Vector3.Normalize(n);
            return hit.Point.Y;
        }
        return float.NaN;
    }

    /// <summary>Once a frame, on the game's thread (the plugin's update, after the step smoothing's).</summary>
    public void Frame(IGameInteropProvider interop, ISigScanner scanner, bool on, bool othersToo, float skirt, float dt, bool aloft, BodyDrop steps, bool walk)
    {
        skirtFollow = float.IsFinite(skirt) ? Math.Clamp(skirt, 0f, 1f) : 0.7f;
        frame++;
        GroundPoints.Clear();
        frameThread = Environment.CurrentManagedThreadId;
        if (!float.IsFinite(dt) || dt <= 0f) dt = 1f / 60f;
        frameDt = MathF.Min(dt, 0.25f);
        CallsPerFrame = callsThisFrame;
        callsThisFrame = 0;
        if (!on || Failed || !EnsureHook(interop, scanner))
        {
            if (active || chars.Count > 0) Release();
            active = false;
            return;
        }
        try
        {
            lock (gate)
            {
                others = othersToo;
                playerAloft = aloft;
                walking = walk;
                LargestLift = largestLift; LargestDrop = largestDrop; Adjusting = adjusting; SkeletonGap = gap;
                largestLift = 0f; largestDrop = 0f; adjusting = 0; gap = 0f;
                WalkingNow = walkingNow;
                walkingNow = 0;
                var mgr = GameObjectManager.Instance();
                if (mgr == null) { ReleaseLocked(); return; }
                var objects = mgr->Objects.IndexSorted;
                player = objects.Length > 0 ? objects[0].Value : null;
                if (GPose && objects.Length > 201 && objects[201].Value != null) player = objects[201].Value;
                if (player == null) { ReleaseLocked(); return; }
                RaysLastFrame = 0;
                CheckKept(objects);
                want.Clear();
                want.Add((nint)player);
                if (others)
                {
                    pick.Clear();
                    var pp = N(player->Position);
                    for (var i = 1; i < objects.Length; i++)
                    {
                        var o = objects[i].Value;
                        if (o == null || o == player || !IsCharacterKind(o) || o->DrawObject == null || !o->DrawObject->IsVisible) continue;
                        var d2 = Vector3.DistanceSquared(N(o->Position), pp);
                        if (d2 < OthersRange * OthersRange && float.IsFinite(d2)) pick.Add(((nint)o, d2));
                    }
                    pick.Sort((a, b) => a.D2.CompareTo(b.D2));
                    for (var i = 0; i < pick.Count && i < MaxOthers; i++) want.Add(pick[i].Key);
                }
                gone.Clear();
                foreach (var (key, c) in chars)
                {
                    var o = c.Index < objects.Length ? objects[c.Index].Value : null;
                    if (o == null || (nint)o != key || o->EntityId != c.EntityId || !want.Contains(key))
                    {
                        if (c.Steps != null && o != null && (nint)o == key && o->EntityId == c.EntityId) c.Steps.IkDrop = 0f;
                        gone.Add(key);
                    }
                }
                foreach (var k in gone) chars.Remove(k);
                foreach (var key in want)
                {
                    var o = (GameObject*)key;
                    if (!chars.TryGetValue(key, out var c))
                    {
                        c = new Chara { EntityId = o->EntityId, Index = o->ObjectIndex };
                        chars[key] = c;
                    }
                    Prepare(o, c, steps);
                    Vector3 at = o->Position;
                    if (float.IsFinite(at.X + at.Y + at.Z)) GroundPoints.Add(at);
                }
                Characters = chars.Count;
                active = true;
            }
        }
        catch (Exception ex) { Fail(ex); Release(); }
    }

    private void Prepare(GameObject* o, Chara c, BodyDrop steps)
    {
        c.Steps = steps.Ensure(o);
        var pos = N(o->Position);
        if (!float.IsFinite(pos.X + pos.Y + pos.Z)) { c.Eligible = false; c.HaveRays = false; return; }
        if (c.HavePos)
        {
            var dx = pos.X - c.LastPos.X;
            var dz = pos.Z - c.LastPos.Z;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist > 4f || MathF.Abs(pos.Y - c.LastPos.Y) > 1.5f) { c.Plan.Reset(); c.Speed = 0f; c.Vel = default; c.Grad = default; c.HavePrevAt = false; }
            else
            {
                var k = 1f - MathF.Exp(-frameDt / 0.1f);
                c.Speed += (dist / frameDt - c.Speed) * k;
                c.Vel += (new Vector2(dx, dz) / frameDt - c.Vel) * k;
                if (dist > 0.005f)
                {
                    var g = new Vector2(dx, dz) / dist * Math.Clamp((pos.Y - c.LastPos.Y) / dist, -1.5f, 1.5f);
                    c.Grad += (g - c.Grad) * (1f - MathF.Exp(-frameDt / 0.25f));
                }
                if (!float.IsFinite(c.Speed + c.Vel.X + c.Vel.Y + c.Grad.X + c.Grad.Y)) { c.Speed = 0f; c.Vel = default; c.Grad = default; }
            }
        }
        c.LastPos = pos;
        c.HavePos = true;
        c.SpeedWeight = 1f - LegIk.SmoothStep(StandSpeed, WalkSpeed, c.Speed);
        c.Moving = walking ? LegIk.SmoothStep(StandSpeed, WalkSpeed, c.Speed) : 0f;
        c.Settle = LegIk.Approach(c.Settle, c.Moving, frameDt / (c.Moving > c.Settle ? 0.15f : MathF.Max(StopTime, 0.05f)));
        var ch = (Character*)o;
        var m = ch->Mode;
        var emote = GPose || Emotes && (m == CharacterModes.EmoteLoop || m == CharacterModes.InPositionLoop || m == CharacterModes.Performance);
        var eligible = (GPose || m == CharacterModes.Normal || m == CharacterModes.Carrying || m == CharacterModes.AnimLock || emote)
                       && !ch->IsJumping() && !(o == player && playerAloft);
        c.HaveRays = false;
        if (!TryPose(o, out var skel, out var pose, out var map, out _)) { c.Eligible = false; return; }
        var t = skel->Transform;
        var up = Vector3.Transform(Vector3.UnitY, N(t.Rotation));
        if (!(up.Y > 0.995f) || !(t.Scale.Y > 0.05f && t.Scale.Y < 20f)) eligible = false;
        if (eligible && emote && !Standing(pose, map!)) eligible = false;
        if (!eligible && c.Plan.W <= 0f) { c.Eligible = false; return; }
        var model = pose->ModelPose.Data;
        Span<Vector3> at = stackalloc Vector3[5];
        at[0] = pos;
        for (var f = 0; f < 2; f++)
        {
            at[1 + f * 2] = ToWorld(skel, V(model[map!.Foot[f]].Translation));
            at[2 + f * 2] = ToWorld(skel, V(model[map.Toe[f]].Translation));
        }
        for (var i = 1; i < 5; i++)
        {
            var cur = at[i];
            if (c.HavePrevAt && float.IsFinite(c.PrevAt[i].X + c.PrevAt[i].Z))
            {
                var d = cur - c.PrevAt[i];
                d.Y = 0f;
                if (d.Length() < 0.3f) at[i] = cur + d;
            }
            c.PrevAt[i] = cur;
        }
        c.HavePrevAt = true;
        for (var i = 0; i < 5; i++)
        {
            var p = at[i];
            if (!float.IsFinite(p.X + p.Z)) { c.Eligible = false; return; }
            var r = c.RayAt[i];
            var moved = MathF.Abs(p.X - r.X) + MathF.Abs(p.Z - r.Z) > 0.015f || MathF.Abs(pos.Y - r.Y) > 0.01f;
            if (!c.RayDone[i] || moved || ++c.RayAge[i] > 30)
            {
                c.Ground[i] = Ray(p.X, pos.Y, p.Z, out c.Normal[i]);
                c.RayAt[i] = new Vector3(p.X, pos.Y, p.Z);
                c.RayAge[i] = 0;
                c.RayDone[i] = true;
                RaysLastFrame++;
            }
        }
        c.SpanL = Horizontal(at[2] - at[1]);
        c.SpanR = Horizontal(at[4] - at[3]);
        if (!float.IsFinite(c.Ground[0]) || MathF.Abs(c.Ground[0] - pos.Y) > 0.25f) eligible = false;
        c.HaveRays = float.IsFinite(c.Ground[0]);
        c.Eligible = eligible;
    }

    private static float Horizontal(Vector3 d) => MathF.Sqrt(d.X * d.X + d.Z * d.Z);

    private void CheckKept(Span<FFXIVClientStructs.Interop.Pointer<GameObject>> objects)
    {
        int of = 0, ok = 0;
        foreach (var (key, c) in chars)
        {
            if (!c.Wrote || c.WroteFrame != frame - 1) continue;
            c.Wrote = false;
            var o = c.Index < objects.Length ? objects[c.Index].Value : null;
            if (o == null || (nint)o != key || o->EntityId != c.EntityId) continue;
            if (!TryPose(o, out _, out var pose, out var map, out _) || (nint)pose != c.WrotePose || c.WroteBone >= map!.Count) continue;
            of++;
            var q = Q(pose->ModelPose.Data[c.WroteBone].Rotation);
            if (MathF.Abs(Quaternion.Dot(q, c.WroteRot)) > 0.99999f) ok++;
        }
        if (of > 0) { KeptOf = of; KeptOk = ok; }
    }

    private void Detour(nint a1, nint a2)
    {
        hook!.Original(a1, a2);
        if (!active) return;
        callsThisFrame++;
        if (Environment.CurrentManagedThreadId != frameThread) OffThread = true;
        try
        {
            lock (gate) { if (active) SolveAll(); }
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void SolveAll()
    {
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        var objects = mgr->Objects.IndexSorted;
        var dt = solvedFrame == frame ? 0f : frameDt;
        solvedFrame = frame;
        foreach (var (key, c) in chars)
        {
            var o = c.Index < objects.Length ? objects[c.Index].Value : null;
            if (o == null || (nint)o != key || o->EntityId != c.EntityId) continue;
            if (!c.Eligible && c.Plan.W <= 0f && c.Plan.Drop == 0f) { if (c.Steps != null) c.Steps.IkDrop = 0f; continue; }
            Solve(o, c, dt);
        }
    }

    private void Solve(GameObject* o, Chara c, float dt)
    {
        if (!TryPose(o, out var skel, out var pose, out var map, out var cb)) { c.Plan.Reset(); if (c.Steps != null) c.Steps.IkDrop = 0f; return; }
        var t = skel->Transform;
        var sy = t.Scale.Y;
        if (!(sy > 0.05f && sy < 20f)) return;
        gap = MathF.Max(gap, Vector3.Distance(N(t.Position), N(cb->DrawObject.Object.Position)));
        var model = pose->GetSyncedPoseModelSpace();
        if (model == null || model->Data == null || model->Length < map!.Count) return;
        var mp = model->Data;
        Span<Vector3> H = stackalloc Vector3[2], K = stackalloc Vector3[2], A = stackalloc Vector3[2], Tt = stackalloc Vector3[2];
        Span<Quaternion> footRot = stackalloc Quaternion[2];
        for (var f = 0; f < 2; f++)
        {
            H[f] = V(mp[map.Thigh[f]].Translation);
            K[f] = V(mp[map.Knee[f]].Translation);
            A[f] = V(mp[map.Foot[f]].Translation);
            Tt[f] = V(mp[map.Toe[f]].Translation);
            footRot[f] = Q(mp[map.Foot[f]].Rotation);
            if (!float.IsFinite(H[f].X + H[f].Y + H[f].Z + K[f].X + K[f].Y + K[f].Z + A[f].X + A[f].Y + A[f].Z + Tt[f].X + Tt[f].Y + Tt[f].Z)) return;
        }
        var legW = map.LegLength * sy;
        Span<FootPlan.Foot> feetIn = stackalloc FootPlan.Foot[2];
        var mv = LegIk.SmoothStep(0f, 1f, c.Settle);
        var agree = AgreeFor(c.Grad.Length());
        Span<float> floorY = stackalloc float[2];   // lowest the ankle may be drawn, in the world
        for (var f = 0; f < 2; f++)
        {
            var aw = ToWorld(skel, A[f]);
            var tw = ToWorld(skel, Tt[f]);
            var prevOk = dt > 0f && c.FootWFrame == frame - 1 && float.IsFinite(c.FootW[f].X);
            if (dt > 0f)
            {
                c.FootSpeed[f] = prevOk ? Horizontal(aw - c.FootW[f]) / dt : float.NaN;
                if (f == 1) c.FootWFrame = frame;
            }
            var dir = aw - c.FootW[f];
            if (dt > 0f) c.FootW[f] = aw;
            var gh = c.Ground[1 + f * 2];
            var gt = c.Ground[2 + f * 2];
            var heelNormal = c.Normal[1 + f * 2];
            var smooth = Math.Clamp(MoveSmooth, 0f, 1f) * mv;
            float rampHeel = gh, rampToe = gt;
            var rampNormal = heelNormal;
            if (WorldReady)
            {
                gh = SeenGround(aw.X, aw.Z, gh, heelNormal, agree, out heelNormal);
                gt = SeenGround(tw.X, tw.Z, gt, Vector3.UnitY, agree, out _);
                // While walking, a swinging foot looks a little ahead for the next tread.
                var sp = c.FootSpeed[f];
                dir.Y = 0f;
                if (mv > 0f && MoveSmooth < 0.01f && float.IsFinite(sp) && sp > FootPlan.StanceFast && dir.Length() > 1e-4f)
                {
                    var p = tw + Vector3.Normalize(dir) * MathF.Min(sp * 0.06f, 0.3f);
                    if (World!.Ground(p.X, p.Z, gt + (0.4f - GroundPiece.Up), out var gw, out _) && gw > gt) gt = gw;
                }
            }
            if (smooth > 0f)
            {
                if (float.IsFinite(rampHeel)) gh = float.Lerp(gh, rampHeel, smooth);
                if (float.IsFinite(rampToe)) gt = float.Lerp(gt, rampToe, smooth);
                heelNormal = Vector3.Normalize(Vector3.Lerp(heelNormal, rampNormal, smooth));
            }
            floorY[f] = gh + MathF.Min(A[f].Y, map.StandAnkle) * sy;
            var hw = ToWorld(skel, H[f]);
            feetIn[f] = new FootPlan.Foot
            {
                Valid = c.HaveRays && float.IsFinite(gh), GHeel = gh, GToe = gt, Span = Horizontal(tw - aw),
                Up = (A[f].Y - map.StandAnkle) / map.LegLength, Speed = c.FootSpeed[f],
                HipDy = hw.Y - aw.Y, HipDh = Horizontal(aw - hw), LegLen = (Vector3.Distance(H[f], K[f]) + Vector3.Distance(K[f], A[f])) * sy,
                Side = RollStrength > 0f ? SideOf(heelNormal, tw - aw) : 0f,
            };
        }
        var rootSeen = float.NaN;
        if (WorldReady && c.RayDone[0] && float.IsFinite(c.Ground[0]))
            rootSeen = float.Lerp(SeenGround(c.RayAt[0].X, c.RayAt[0].Z, c.Ground[0], Vector3.UnitY, agree, out _), c.Ground[0],
                Math.Clamp(MoveSmooth, 0f, 1f) * mv);
        var inp = new FootPlan.Input
        {
            Eligible = c.Eligible && c.HaveRays,
            SpeedWeight = c.SpeedWeight,
            Moving = mv,
            GRoot = c.Ground[0],
            GRootSeen = rootSeen,
            Roll = RollStrength,
            X = c.Steps?.X ?? 0f,
            Applied = c.Steps?.Applied ?? 0f,
            MaxLift = 0.65f * legW,
            MaxDrop = 0.4f * legW,
            Dt = dt,
            L = feetIn[0],
            R = feetIn[1],
        };
        c.Plan.Update(inp, out var plan);
        if (mv > 0.5f && c.Plan.W > 0.5f) walkingNow++;
        // Moving: keep only part of the correction, so the walk and run cycles stay recognisable.
        var calm = Math.Clamp(MoveSmooth, 0f, 1f) * mv;
        var keep = 1f - 0.6f * calm;
        if (c.Steps != null) c.Steps.IkDrop = c.Plan.Drop * keep * float.Lerp(Math.Clamp(StandDrop, 0f, 1f), 1f, mv);
        if (-c.Plan.Drop > largestDrop) largestDrop = -c.Plan.Drop;
        var any = false;
        for (var f = 0; f < 2; f++)
        {
            var shift = f == 0 ? plan.ShiftL : plan.ShiftR;
            var pitch = f == 0 ? plan.PitchL : plan.PitchR;
            var weight = f == 0 ? plan.WeightL : plan.WeightR;
            if (calm > 0f && weight > 0.001f)
            {
                // Damp the step height from the undropped body; the cap stops knees folding on steep stairs.
                var cap = float.Lerp(0.65f * legW, 0.12f * legW, calm);
                var rel = shift / weight + inp.Applied;
                shift = (Math.Clamp(rel * keep, -cap, cap) - inp.Applied) * weight;
                pitch *= keep;
            }
            var side = f == 0 ? plan.SideL : plan.SideR;
            // Standing: measure the ankle as drawn now (body drop included) and never leave it under the floor.
            var still = c.Plan.W * (1f - mv);
            if (still > 0f && float.IsFinite(floorY[f]))
            {
                var under = floorY[f] - ToWorld(skel, A[f]).Y - shift;
                if (under > 0f) shift += MathF.Min(under, 0.65f * legW) * still;
            }
            if (MathF.Abs(shift) < 0.002f && MathF.Abs(pitch) < 0.002f && MathF.Abs(side) < 0.003f) continue;
            var fwd = Tt[f] - A[f];
            fwd.Y = 0f;
            var target = A[f] + new Vector3(0f, shift / sy, 0f);
            if (!LegIk.Solve(H[f], K[f], A[f], target, map.Forward, out var q1, out var q2, out _, out _, SoftKnee)) continue;
            var tilt = LegIk.Tilt(fwd, pitch, side);
            var th = pose->AccessBoneModelSpace(map.Thigh[f], hkaPose.PropagateOrNot.Propagate);
            if (th == null) continue;
            SetRot(th, q1 * Q(th->Rotation));
            var kn = pose->AccessBoneModelSpace(map.Knee[f], hkaPose.PropagateOrNot.Propagate);
            if (kn != null) SetRot(kn, q2 * Q(kn->Rotation));
            var ft = pose->AccessBoneModelSpace(map.Foot[f], hkaPose.PropagateOrNot.Propagate);
            if (ft != null) SetRot(ft, tilt * footRot[f]);
            if (skirtFollow > 0f && MathF.Abs(q1.W) < 0.9997f)
            {
                FollowSkirt(pose, map.SkirtF[f], q1, skirtFollow);
                FollowSkirt(pose, map.SkirtS[f], q1, skirtFollow * 0.5f);
            }
            any = true;
            if (MathF.Abs(shift) > largestLift) largestLift = MathF.Abs(shift);
        }
        if (!any) return;
        pose->GetSyncedPoseLocalSpace();
        var after = pose->GetSyncedPoseModelSpace();
        adjusting++;
        Solved++;
        if (after != null && after->Data != null)
        {
            c.Wrote = true;
            c.WrotePose = (nint)pose;
            c.WroteBone = map.Thigh[MathF.Abs(plan.ShiftL) >= MathF.Abs(plan.ShiftR) ? 0 : 1];
            c.WroteRot = Q(after->Data[c.WroteBone].Rotation);
            c.WroteFrame = frame;
        }
    }

    private static void FollowSkirt(hkaPose* pose, int bone, Quaternion thigh, float share)
    {
        if (bone < 0 || share <= 0f) return;
        var t = pose->AccessBoneModelSpace(bone, hkaPose.PropagateOrNot.Propagate);
        if (t == null) return;
        SetRot(t, Quaternion.Slerp(Quaternion.Identity, thigh, share) * Q(t->Rotation));
    }

    /// <summary>The player's five ground rays, for the debug overlay.</summary>
    public void CopyOverlay(List<(Vector3 At, float Hit, float Model)> rays)
    {
        rays.Clear();
        lock (gate)
        {
            if (player == null || !chars.TryGetValue((nint)player, out var c) || !c.HaveRays) return;
            for (var i = 0; i < 5; i++) rays.Add((c.RayAt[i], c.Ground[i],
                World != null && World.Ground(c.RayAt[i].X, c.RayAt[i].Z, c.Ground[i], out var h, out _) ? h : float.NaN));
        }
    }

    private void ReleaseLocked()
    {
        foreach (var (_, c) in chars) if (c.Steps != null) c.Steps.IkDrop = 0f;
        chars.Clear();
        Characters = 0;
        active = false;
    }

    /// <summary>Off (cutscenes, GPose, loading, unloading).</summary>
    public void Release()
    {
        try { lock (gate) ReleaseLocked(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Foot IK: releasing failed."); }
    }

    public void Dispose()
    {
        active = false;
        hook?.Disable();
        Release();
        hook?.Dispose();
        hook = null;
    }
}
