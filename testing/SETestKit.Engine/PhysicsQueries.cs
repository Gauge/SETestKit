using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>Raycasts, shape casts, overlap queries, and phantom enter/leave callbacks.</summary>
    public static unsafe partial class Physics
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BodyCollisionRecord
        {
            public IntPtr Body;
            public uint ShapeKey;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct ShapePathRecord
        {
            public fixed uint Keys[8];
            public int Count;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct HitInfoRecord
        {
            public IntPtr Body;
            public ShapePathRecord ShapeKeys;
            public Vector3 Position;
            public Vector3 Normal;
            public float Fraction;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct ShapeCollisionRecord
        {
            public fixed uint Keys[8];
            public uint Count;
        }

        sealed class AabbPhantom
        {
            public IntPtr At, World;
            public Vector3 Min, Max;
            public uint Filter;
            public Action<IntPtr, IntPtr> Added;
            public Action<IntPtr, IntPtr> Removed;
            public readonly List<IntPtr> Overlapping = new List<IntPtr>();
        }

        static readonly ConcurrentDictionary<IntPtr, AabbPhantom> AabbPhantoms = new ConcurrentDictionary<IntPtr, AabbPhantom>();

        static PhantomCallbackShape PhantomCallbackOf(Body body)
        {
            Shape shape;
            if (!Shapes.TryGetValue(body.Shape, out shape))
                return null;
            if (shape is PhantomCallbackShape direct)
                return direct;
            if (shape is BvShape bv)
            {
                Shape child;
                if (Shapes.TryGetValue(bv.Child, out child) && child is PhantomCallbackShape callback)
                    return callback;
            }
            return null;
        }

        static bool IsPhantomBody(Body body) { return PhantomCallbackOf(body) != null; }

        static BoundingBox WorldBoundsOf(Shape shape, Matrix worldTransform)
        {
            BoundingBox local = shape.GetLocalBounds();
            Vector3 center = (local.Min + local.Max) * 0.5f;
            Vector3 half = (local.Max - local.Min) * 0.5f;
            Matrix centered = Matrix.CreateTranslation(center) * worldTransform;
            return TransformBoxBounds(half, centered);
        }

        // ---- phantoms

        public static IntPtr HkpAabbPhantom_Create(Vector3 min, Vector3 max, uint filter, Delegate added, Delegate removed)
        {
            var phantom = new AabbPhantom
            {
                At = Memory.New(),
                Min = min,
                Max = max,
                Filter = filter,
                Added = BindTwoPointers(added),
                Removed = BindTwoPointers(removed),
            };
            AabbPhantoms[phantom.At] = phantom;
            return phantom.At;
        }

        public static void HkpAabbPhantom_GetAabb(IntPtr instance, out Vector3 min, out Vector3 max)
        {
            AabbPhantom phantom;
            if (AabbPhantoms.TryGetValue(instance, out phantom))
            {
                min = phantom.Min;
                max = phantom.Max;
                return;
            }
            min = max = Vector3.Zero;
        }

        public static void HkpAabbPhantom_SetAabb(IntPtr instance, Vector3 min, Vector3 max)
        {
            AabbPhantom phantom;
            if (AabbPhantoms.TryGetValue(instance, out phantom))
            {
                phantom.Min = min;
                phantom.Max = max;
            }
        }

        public static void HkpAabbPhantom_Release(IntPtr instance)
        {
            AabbPhantom phantom;
            if (AabbPhantoms.TryRemove(instance, out phantom) && phantom.World != IntPtr.Zero)
                HkWorld_RemovePhantom(phantom.World, instance);
        }

        public static void HkWorld_AddPhantom(IntPtr world, IntPtr handle)
        {
            AabbPhantom phantom;
            if (AabbPhantoms.TryGetValue(handle, out phantom))
            {
                phantom.World = world;
                WorldState state = WorldOf(world);
                if (!state.AabbPhantoms.Contains(phantom))
                    state.AabbPhantoms.Add(phantom);
            }
        }

        public static void HkWorld_RemovePhantom(IntPtr world, IntPtr handle)
        {
            AabbPhantom phantom;
            if (!AabbPhantoms.TryGetValue(handle, out phantom))
                return;
            WorldState state;
            if (Worlds.TryGetValue(world, out state))
                state.AabbPhantoms.Remove(phantom);
            foreach (IntPtr other in new List<IntPtr>(phantom.Overlapping))
                phantom.Removed?.Invoke(phantom.At, other);
            phantom.Overlapping.Clear();
            phantom.World = IntPtr.Zero;
        }

        public static IntPtr HkSimpleShapePhantom_Create(IntPtr shape) { return HkSimpleShapePhantom_CreateWithLayer(shape, 0); }

        public static IntPtr HkSimpleShapePhantom_CreateWithLayer(IntPtr shape, int layer)
        {
            IntPtr handle = Memory.New();
            Memory.Set(handle, "Shape", shape);
            Memory.Set(handle, "Layer", layer);
            return handle;
        }

        public static IntPtr HkSimpleShapePhantom_GetShape(IntPtr instance) { return Memory.Get<IntPtr>(instance, "Shape"); }

        public static void HkSimpleShapePhantom_SetTransform(IntPtr instance, Matrix matrix) { Memory.Set(instance, "Transform", matrix); }

        static void ClearPhantomOverlaps(WorldState state, Body leaving)
        {
            PhantomCallbackShape ownCallback = PhantomCallbackOf(leaving);
            if (ownCallback != null && leaving.PhantomOverlaps.Count > 0)
            {
                IntPtr[] previous = new IntPtr[leaving.PhantomOverlaps.Count];
                leaving.PhantomOverlaps.CopyTo(previous);
                leaving.PhantomOverlaps.Clear();
                for (int i = 0; i < previous.Length; i++)
                    ownCallback.Leave?.Invoke(ownCallback.At, previous[i]);
            }
            for (int i = 0; i < state.Bodies.Count; i++)
            {
                Body other = state.Bodies[i];
                if (other == leaving || !other.PhantomOverlaps.Remove(leaving.At))
                    continue;
                PhantomCallbackShape callback = PhantomCallbackOf(other);
                callback?.Leave?.Invoke(callback.At, leaving.At);
            }
            for (int i = 0; i < state.AabbPhantoms.Count; i++)
            {
                AabbPhantom phantom = state.AabbPhantoms[i];
                if (phantom.Overlapping.Remove(leaving.At))
                    phantom.Removed?.Invoke(phantom.At, leaving.At);
            }
        }

        static void UpdatePhantoms(WorldState state)
        {
            CollisionFilter filter = FilterOfWorld(state.At);
            var events = new List<(Action<IntPtr, IntPtr> Callback, IntPtr Source, IntPtr Target)>();
            int count = state.Bodies.Count;
            var snapshot = new Body[count];
            state.Bodies.CopyTo(snapshot);

            for (int i = 0; i < count; i++)
            {
                Body phantom = snapshot[i];
                PhantomCallbackShape callback = PhantomCallbackOf(phantom);
                if (callback == null)
                    continue;
                Shape phantomShape;
                if (!Shapes.TryGetValue(phantom.Shape, out phantomShape))
                    continue;
                Primitive[] phantomPrimitives = phantomShape.GetPrimitives();
                if (phantomPrimitives.Length == 0)
                    continue;
                Matrix phantomMatrix = phantom.Matrix;
                BoundingBox phantomBounds = WorldBoundsOf(phantomShape, phantomMatrix);
                var current = new List<IntPtr>();
                var currentSet = new HashSet<IntPtr>();

                for (int j = 0; j < count; j++)
                {
                    Body other = snapshot[j];
                    if (other == phantom || IsPhantomBody(other))
                        continue;
                    if (filter != null && !filter.CanCollide(phantom.Filter, other.Filter))
                        continue;
                    Shape otherShape;
                    if (!Shapes.TryGetValue(other.Shape, out otherShape))
                        continue;
                    Primitive[] otherPrimitives = otherShape.GetPrimitives();
                    if (otherPrimitives.Length == 0)
                        continue;
                    Matrix otherMatrix = other.Matrix;
                    if (!phantomBounds.Intersects(WorldBoundsOf(otherShape, otherMatrix)))
                        continue;
                    if (PrimitivesListOverlap(phantomPrimitives, phantomMatrix, otherPrimitives, otherMatrix) && currentSet.Add(other.At))
                        current.Add(other.At);
                }

                for (int c = 0; c < current.Count; c++)
                {
                    IntPtr hit = current[c];
                    if (!phantom.PhantomOverlaps.Contains(hit))
                    {
                        phantom.PhantomOverlaps.Add(hit);
                        if (callback.Enter != null)
                            events.Add((callback.Enter, callback.At, hit));
                    }
                }

                for (int g = phantom.PhantomOverlaps.Count - 1; g >= 0; g--)
                {
                    IntPtr old = phantom.PhantomOverlaps[g];
                    if (!currentSet.Contains(old))
                    {
                        phantom.PhantomOverlaps.RemoveAt(g);
                        if (callback.Leave != null)
                            events.Add((callback.Leave, callback.At, old));
                    }
                }
            }

            for (int i = 0; i < state.AabbPhantoms.Count; i++)
            {
                AabbPhantom phantom = state.AabbPhantoms[i];
                BoundingBox box = new BoundingBox(phantom.Min, phantom.Max);
                var current = new List<IntPtr>();
                var currentSet = new HashSet<IntPtr>();
                for (int j = 0; j < count; j++)
                {
                    Body other = snapshot[j];
                    if (IsPhantomBody(other))
                        continue;
                    if (filter != null && !filter.CanCollide(phantom.Filter, other.Filter))
                        continue;
                    Shape otherShape;
                    if (!Shapes.TryGetValue(other.Shape, out otherShape))
                        continue;
                    if (box.Intersects(WorldBoundsOf(otherShape, other.Matrix)) && currentSet.Add(other.At))
                        current.Add(other.At);
                }
                for (int c = 0; c < current.Count; c++)
                {
                    IntPtr hit = current[c];
                    if (!phantom.Overlapping.Contains(hit))
                    {
                        phantom.Overlapping.Add(hit);
                        if (phantom.Added != null)
                            events.Add((phantom.Added, phantom.At, hit));
                    }
                }
                for (int g = phantom.Overlapping.Count - 1; g >= 0; g--)
                {
                    IntPtr old = phantom.Overlapping[g];
                    if (!currentSet.Contains(old))
                    {
                        phantom.Overlapping.RemoveAt(g);
                        if (phantom.Removed != null)
                            events.Add((phantom.Removed, phantom.At, old));
                    }
                }
            }

            for (int i = 0; i < events.Count; i++)
                events[i].Callback(events[i].Source, events[i].Target);
        }

        // ---- raycasts

        static HitInfoRecord MakeHit(IntPtr body, uint shapeKey, Vector3 position, Vector3 normal, float fraction)
        {
            var hit = new HitInfoRecord
            {
                Body = body,
                Position = position,
                Normal = normal,
                Fraction = fraction,
            };
            if (shapeKey != uint.MaxValue)
            {
                hit.ShapeKeys.Keys[0] = shapeKey;
                hit.ShapeKeys.Count = 1;
            }
            return hit;
        }

        public static void HkWorld_CastRayAll(IntPtr world, Vector3 from, Vector3 to, int raycastFilterLayer, IntPtr buffer)
        {
            var hits = new List<HitInfoRecord>();
            WorldState state;
            if (!Worlds.TryGetValue(world, out state))
            {
                WriteBuffer<HitInfoRecord>(buffer, ReadOnlySpan<HitInfoRecord>.Empty);
                return;
            }
            CollisionFilter filter = FilterOfWorld(world);
            uint queryFilter = (uint)(raycastFilterLayer & 31);
            Vector3 delta = to - from;
            if (delta.LengthSquared() < 1e-12f)
            {
                WriteBuffer<HitInfoRecord>(buffer, ReadOnlySpan<HitInfoRecord>.Empty);
                return;
            }
            BoundingBox rayBounds = new BoundingBox(Vector3.Min(from, to), Vector3.Max(from, to));

            for (int i = 0; i < state.Bodies.Count; i++)
            {
                Body body = state.Bodies[i];
                if (IsPhantomBody(body))
                    continue;
                if (filter != null && !filter.CanCollide(queryFilter, body.Filter))
                    continue;
                Shape shape;
                if (!Shapes.TryGetValue(body.Shape, out shape))
                    continue;
                Matrix bodyMatrix = body.Matrix;
                if (!rayBounds.Intersects(WorldBoundsOf(shape, bodyMatrix)))
                    continue;
                float bestFraction = float.MaxValue;
                Vector3 bestNormal = Vector3.Up;
                uint bestKey = uint.MaxValue;
                Primitive[] primitives = shape.GetPrimitives();
                for (int p = 0; p < primitives.Length; p++)
                {
                    float fraction;
                    Vector3 normal;
                    if (RayHitPrimitive(from, to, in primitives[p], bodyMatrix, out fraction, out normal) && fraction < bestFraction)
                    {
                        bestFraction = fraction;
                        bestNormal = normal;
                        bestKey = primitives[p].ShapeKey;
                    }
                }
                if (bestFraction <= 1f)
                    hits.Add(MakeHit(body.At, bestKey, from + delta * bestFraction, bestNormal, bestFraction));
            }
            hits.Sort((a, b) => a.Fraction.CompareTo(b.Fraction));
            WriteBuffer<HitInfoRecord>(buffer, hits.ToArray());
        }

        public static bool HkWorld_CastRayFilterLayer(IntPtr world, Vector3 from, Vector3 to, int raycastFilterLayer, bool useFilter, IntPtr hitInfo)
        {
            float unused;
            uint filterInfo = useFilter ? (uint)(raycastFilterLayer & 31) : uint.MaxValue;
            return CastRayClosest(world, from, to, filterInfo, useFilter, out unused, (HitInfoRecord*)hitInfo);
        }

        public static bool HkWorld_CastRayCollisionFilter(IntPtr world, Vector3 from, Vector3 to, uint collisionFilter, bool ignoreConvexShape, out float outConvexRadius, IntPtr hitInfo)
        {
            return CastRayClosest(world, from, to, collisionFilter, true, out outConvexRadius, (HitInfoRecord*)hitInfo);
        }

        static bool CastRayClosest(IntPtr world, Vector3 from, Vector3 to, uint queryFilter, bool useFilter, out float convexRadius, HitInfoRecord* output)
        {
            convexRadius = 0;
            WorldState state;
            if (!Worlds.TryGetValue(world, out state))
                return false;
            Vector3 delta = to - from;
            if (delta.LengthSquared() < 1e-12f)
                return false;
            CollisionFilter filter = FilterOfWorld(world);
            BoundingBox rayBounds = new BoundingBox(Vector3.Min(from, to), Vector3.Max(from, to));

            float bestFraction = float.MaxValue;
            Vector3 bestNormal = Vector3.Up;
            uint bestKey = uint.MaxValue;
            Body bestBody = null;

            for (int i = 0; i < state.Bodies.Count; i++)
            {
                Body body = state.Bodies[i];
                if (IsPhantomBody(body))
                    continue;
                if (useFilter)
                {
                    if (filter != null && !filter.CanCollide(queryFilter, body.Filter))
                        continue;
                }
                else if ((body.Filter & 31u) == 19u)
                {
                    continue;
                }
                Shape shape;
                if (!Shapes.TryGetValue(body.Shape, out shape))
                    continue;
                Matrix bodyMatrix = body.Matrix;
                if (!rayBounds.Intersects(WorldBoundsOf(shape, bodyMatrix)))
                    continue;
                Primitive[] primitives = shape.GetPrimitives();
                for (int p = 0; p < primitives.Length; p++)
                {
                    float fraction;
                    Vector3 normal;
                    if (RayHitPrimitive(from, to, in primitives[p], bodyMatrix, out fraction, out normal) && fraction < bestFraction)
                    {
                        bestFraction = fraction;
                        bestNormal = normal;
                        bestKey = primitives[p].ShapeKey;
                        bestBody = body;
                    }
                }
            }

            if (bestBody == null || bestFraction > 1f)
                return false;
            convexRadius = HkShape_GetConvexRadius(bestBody.Shape);
            *output = MakeHit(bestBody.At, bestKey, from + delta * bestFraction, bestNormal, bestFraction);
            return true;
        }

        public static uint HkShape_CastRayCollectSingleHit(IntPtr instance, Vector3 from, Vector3 to)
        {
            Shape shape;
            if (!Shapes.TryGetValue(instance, out shape))
                return uint.MaxValue;
            Primitive[] primitives = shape.GetPrimitives();
            float best = float.MaxValue;
            uint bestKey = uint.MaxValue;
            for (int i = 0; i < primitives.Length; i++)
            {
                float fraction;
                Vector3 normal;
                if (RayHitPrimitive(from, to, in primitives[i], Matrix.Identity, out fraction, out normal) && fraction < best)
                {
                    best = fraction;
                    bestKey = primitives[i].ShapeKey;
                }
            }
            return best <= 1f ? bestKey : uint.MaxValue;
        }

        // ---- overlap and penetration queries

        public static void HkWorld_GetPenetrationsShape(IntPtr world, IntPtr bodyCollector, IntPtr shapeHandle, Vector3 translation, Quaternion rotation, int filterLayer, IntPtr buffer)
        {
            Shape queryShape;
            if (!Shapes.TryGetValue(shapeHandle, out queryShape))
            {
                WriteBuffer<BodyCollisionRecord>(buffer, ReadOnlySpan<BodyCollisionRecord>.Empty);
                return;
            }
            Matrix queryMatrix = Matrix.CreateFromQuaternion(rotation);
            queryMatrix.Translation = translation;
            GetPenetrationsPrimitives(world, queryShape.GetPrimitives(), WorldBoundsOf(queryShape, queryMatrix), queryMatrix, filterLayer, buffer);
        }

        public static void HkWorld_GetPenetrationsBox(IntPtr world, IntPtr bodyCollector, Vector3 halfExtents, Vector3 translation, Quaternion rotation, int filterLayer, IntPtr buffer)
        {
            Matrix queryMatrix = Matrix.CreateFromQuaternion(rotation);
            queryMatrix.Translation = translation;
            var primitive = new Primitive
            {
                Kind = ShapeType.Box,
                ShapeKey = uint.MaxValue,
                Transform = Matrix.Identity,
                HalfExtents = Vector3.Max(halfExtents, new Vector3(0.005f)),
                Bounds = new BoundingBox(-halfExtents, halfExtents),
            };
            GetPenetrationsPrimitives(world, new[] { primitive }, TransformBoxBounds(primitive.HalfExtents, queryMatrix), queryMatrix, filterLayer, buffer);
        }

        static void GetPenetrationsPrimitives(IntPtr world, Primitive[] queryPrimitives, BoundingBox queryBounds, Matrix queryMatrix, int filterLayer, IntPtr buffer)
        {
            var results = new List<BodyCollisionRecord>();
            WorldState state;
            if (!Worlds.TryGetValue(world, out state) || queryPrimitives.Length == 0)
            {
                WriteBuffer<BodyCollisionRecord>(buffer, ReadOnlySpan<BodyCollisionRecord>.Empty);
                return;
            }
            CollisionFilter filter = FilterOfWorld(world);
            uint queryFilter = (uint)filterLayer;

            for (int i = 0; i < state.Bodies.Count; i++)
            {
                Body body = state.Bodies[i];
                if (IsPhantomBody(body))
                    continue;
                if (filter != null && !filter.CanCollide(queryFilter, body.Filter))
                    continue;
                Shape bodyShape;
                if (!Shapes.TryGetValue(body.Shape, out bodyShape))
                    continue;
                Matrix bodyMatrix = body.Matrix;
                if (!queryBounds.Intersects(WorldBoundsOf(bodyShape, bodyMatrix)))
                    continue;
                Primitive[] bodyPrimitives = bodyShape.GetPrimitives();
                for (int b = 0; b < bodyPrimitives.Length; b++)
                {
                    for (int q = 0; q < queryPrimitives.Length; q++)
                    {
                        if (PrimitivesOverlap(in queryPrimitives[q], queryMatrix, in bodyPrimitives[b], bodyMatrix))
                        {
                            results.Add(new BodyCollisionRecord { Body = body.At, ShapeKey = bodyPrimitives[b].ShapeKey });
                            break;
                        }
                    }
                }
            }
            WriteBuffer<BodyCollisionRecord>(buffer, results.ToArray());
        }

        public static void HkWorld_GetPenetrationsShapeShape(IntPtr world, IntPtr bodyCollector, IntPtr shape1, Vector3 translation1, Quaternion rotation1, IntPtr shape2, Vector3 translation2, Quaternion rotation2, IntPtr buffer)
        {
            Shape first, second;
            if (!Shapes.TryGetValue(shape1, out first) || !Shapes.TryGetValue(shape2, out second))
            {
                WriteBuffer<ShapeCollisionRecord>(buffer, ReadOnlySpan<ShapeCollisionRecord>.Empty);
                return;
            }
            Matrix m1 = Matrix.CreateFromQuaternion(rotation1);
            m1.Translation = translation1;
            Matrix m2 = Matrix.CreateFromQuaternion(rotation2);
            m2.Translation = translation2;
            if (!WorldBoundsOf(first, m1).Intersects(WorldBoundsOf(second, m2)))
            {
                WriteBuffer<ShapeCollisionRecord>(buffer, ReadOnlySpan<ShapeCollisionRecord>.Empty);
                return;
            }
            var hits = new List<ShapeCollisionRecord>();
            Primitive[] p1 = first.GetPrimitives();
            Primitive[] p2 = second.GetPrimitives();
            for (int i = 0; i < p1.Length; i++)
            {
                for (int j = 0; j < p2.Length; j++)
                {
                    if (PrimitivesOverlap(in p1[i], m1, in p2[j], m2))
                    {
                        var record = new ShapeCollisionRecord();
                        uint key = p2[j].ShapeKey != uint.MaxValue ? p2[j].ShapeKey : p1[i].ShapeKey;
                        if (key != uint.MaxValue)
                        {
                            record.Keys[0] = key;
                            record.Count = 1;
                        }
                        hits.Add(record);
                    }
                }
            }
            WriteBuffer<ShapeCollisionRecord>(buffer, hits.ToArray());
        }

        public static bool HkWorld_IsPenetratingShapeShape(IntPtr world, IntPtr shape1, Vector3 translation1, Quaternion rotation1, IntPtr shape2, Vector3 translation2, Quaternion rotation2)
        {
            Matrix m1 = Matrix.CreateFromQuaternion(rotation1);
            m1.Translation = translation1;
            Matrix m2 = Matrix.CreateFromQuaternion(rotation2);
            m2.Translation = translation2;
            return HkWorld_IsPenetratingShapeShapeTransform(world, shape1, m1, shape2, m2);
        }

        public static bool HkWorld_IsPenetratingShapeShapeTransform(IntPtr world, IntPtr shape1, Matrix transform1, IntPtr shape2, Matrix transform2)
        {
            Shape first, second;
            if (!Shapes.TryGetValue(shape1, out first) || !Shapes.TryGetValue(shape2, out second))
                return false;
            if (!WorldBoundsOf(first, transform1).Intersects(WorldBoundsOf(second, transform2)))
                return false;
            return PrimitivesListOverlap(first.GetPrimitives(), transform1, second.GetPrimitives(), transform2);
        }

        // ---- shape casts

        public static bool HkWorld_CastShape(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix transform, int filterLayer, float extraPenetration, out float outResult)
        {
            HitInfoRecord hit;
            if (CastShapeClosest(world, to, shapeHandle, transform, (uint)(filterLayer & 31), out hit))
            {
                outResult = hit.Fraction;
                return true;
            }
            outResult = 1f;
            return false;
        }

        public static bool HkWorld_CastShapeReturnPoint(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix transform, int filterLayer, float extraPenetration, out Vector3 outPosition)
        {
            HitInfoRecord hit;
            if (CastShapeClosest(world, to, shapeHandle, transform, (uint)(filterLayer & 31), out hit))
            {
                outPosition = hit.Position;
                return true;
            }
            outPosition = Vector3.Zero;
            return false;
        }

        public static bool HkWorld_CastShapeReturnContactData(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix transform, uint collisionFilterInfo, float extraPenetration, out Vector3 outPosition, out Vector3 outNormal, out float outDistance)
        {
            HitInfoRecord hit;
            if (CastShapeClosest(world, to, shapeHandle, transform, collisionFilterInfo, out hit))
            {
                outPosition = hit.Position;
                outNormal = hit.Normal;
                outDistance = hit.Fraction;
                return true;
            }
            outPosition = Vector3.Zero;
            outNormal = Vector3.Up;
            outDistance = 1f;
            return false;
        }

        public static bool HkWorld_CastShapeReturnContactBodyData(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix transform, uint collisionFilterInfo, float extraPenetration, IntPtr hitInfo)
        {
            HitInfoRecord hit;
            if (!CastShapeClosest(world, to, shapeHandle, transform, collisionFilterInfo, out hit))
                return false;
            *(HitInfoRecord*)hitInfo = hit;
            return true;
        }

        public static bool HkWorld_CastShapeReturnContactBodyDatas(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix transform, uint collisionFilterInfo, float extraPenetration, IntPtr buffer)
        {
            HitInfoRecord hit;
            if (!CastShapeClosest(world, to, shapeHandle, transform, collisionFilterInfo, out hit))
            {
                WriteBuffer<HitInfoRecord>(buffer, ReadOnlySpan<HitInfoRecord>.Empty);
                return false;
            }
            WriteBuffer<HitInfoRecord>(buffer, new[] { hit });
            return true;
        }

        static bool CastShapeClosest(IntPtr world, Vector3 to, IntPtr shapeHandle, Matrix startTransform, uint queryFilter, out HitInfoRecord bestHit)
        {
            bestHit = default(HitInfoRecord);
            WorldState state;
            Shape queryShape;
            if (!Worlds.TryGetValue(world, out state) || !Shapes.TryGetValue(shapeHandle, out queryShape))
                return false;
            Primitive[] queryPrimitives = queryShape.GetPrimitives();
            if (queryPrimitives.Length == 0)
                return false;

            Vector3 start = startTransform.Translation;
            Vector3 sweep = to - start;
            BoundingBox startBounds = WorldBoundsOf(queryShape, startTransform);
            BoundingBox endBounds = new BoundingBox(startBounds.Min + sweep, startBounds.Max + sweep);
            BoundingBox sweptBounds = BoundingBox.CreateMerged(startBounds, endBounds);
            CollisionFilter filter = FilterOfWorld(world);

            float bestT = float.MaxValue;
            Body bestBody = null;
            uint bestKey = uint.MaxValue;
            Vector3 bestNormal = sweep.LengthSquared() > 1e-8f ? -Vector3.Normalize(sweep) : Vector3.Up;

            for (int i = 0; i < state.Bodies.Count; i++)
            {
                Body body = state.Bodies[i];
                if (IsPhantomBody(body))
                    continue;
                if (filter != null && !filter.CanCollide(queryFilter, body.Filter))
                    continue;
                Shape bodyShape;
                if (!Shapes.TryGetValue(body.Shape, out bodyShape))
                    continue;
                Matrix bodyMatrix = body.Matrix;
                if (!sweptBounds.Intersects(WorldBoundsOf(bodyShape, bodyMatrix)))
                    continue;
                Primitive[] bodyPrimitives = bodyShape.GetPrimitives();
                for (int b = 0; b < bodyPrimitives.Length; b++)
                {
                    if (PrimitivesListOverlapSingle(queryPrimitives, startTransform, in bodyPrimitives[b], bodyMatrix))
                    {
                        bestT = 0f;
                        bestBody = body;
                        bestKey = bodyPrimitives[b].ShapeKey;
                        break;
                    }
                    // Coarse march along sweep, then binary refinement on first overlap.
                    const int samples = 16;
                    float limit = Math.Min(1f, bestT);
                    for (int s = 1; s <= samples; s++)
                    {
                        float t = limit * s / samples;
                        Matrix moved = startTransform;
                        moved.Translation = start + sweep * t;
                        if (PrimitivesListOverlapSingle(queryPrimitives, moved, in bodyPrimitives[b], bodyMatrix))
                        {
                            float lo = limit * (s - 1) / samples;
                            float hi = t;
                            for (int iter = 0; iter < 10; iter++)
                            {
                                float mid = (lo + hi) * 0.5f;
                                moved.Translation = start + sweep * mid;
                                if (PrimitivesListOverlapSingle(queryPrimitives, moved, in bodyPrimitives[b], bodyMatrix))
                                    hi = mid;
                                else
                                    lo = mid;
                            }
                            if (hi < bestT)
                            {
                                bestT = hi;
                                bestBody = body;
                                bestKey = bodyPrimitives[b].ShapeKey;
                            }
                            break;
                        }
                    }
                }
                if (bestT == 0f)
                    break;
            }

            if (bestBody == null || bestT > 1f)
                return false;
            bestHit = MakeHit(bestBody.At, bestKey, start + sweep * bestT, bestNormal, bestT);
            return true;
        }

        // ---- primitive raycast and overlap geometry

        static bool PrimitivesListOverlap(Primitive[] first, Matrix matrixA, Primitive[] second, Matrix matrixB)
        {
            for (int i = 0; i < first.Length; i++)
                for (int j = 0; j < second.Length; j++)
                    if (PrimitivesOverlap(in first[i], matrixA, in second[j], matrixB))
                        return true;
            return false;
        }

        static bool PrimitivesListOverlapSingle(Primitive[] first, Matrix matrixA, in Primitive second, Matrix matrixB)
        {
            for (int i = 0; i < first.Length; i++)
                if (PrimitivesOverlap(in first[i], matrixA, in second, matrixB))
                    return true;
            return false;
        }

        static bool RayHitPrimitive(Vector3 from, Vector3 to, in Primitive primitive, Matrix bodyMatrix, out float fraction, out Vector3 normal)
        {
            fraction = float.MaxValue;
            normal = Vector3.Up;
            Matrix full = primitive.Transform * bodyMatrix;
            Matrix inverse = Matrix.Invert(full);
            Vector3 localFrom = Vector3.Transform(from, inverse);
            Vector3 localTo = Vector3.Transform(to, inverse);
            Vector3 localDir = localTo - localFrom;
            Vector3 localNormal;

            bool hit;
            if (primitive.Kind == ShapeType.Box)
                hit = RayHitBox(localFrom, localDir, primitive.HalfExtents, out fraction, out localNormal);
            else if (primitive.Kind == ShapeType.Sphere)
                hit = RayHitSphere(localFrom, localDir, primitive.Radius, out fraction, out localNormal);
            else if (primitive.Kind == ShapeType.Capsule)
                hit = RayHitCapsule(localFrom, localDir, primitive.PointA, primitive.PointB, primitive.Radius, out fraction, out localNormal);
            else if (primitive.Kind == ShapeType.Cylinder)
                hit = RayHitCylinder(localFrom, localDir, primitive.PointA, primitive.PointB, primitive.Radius, out fraction, out localNormal);
            else if (primitive.Kind == ShapeType.ConvexVertices)
                hit = RayHitBox(localFrom - primitive.Bounds.Center, localDir, Vector3.Max(primitive.Bounds.HalfExtents, new Vector3(0.005f)), out fraction, out localNormal);
            else
                return false;

            if (!hit)
                return false;
            normal = Vector3.TransformNormal(localNormal, full);
            float len = normal.Length();
            normal = len > 1e-6f ? normal / len : Vector3.Up;
            return true;
        }

        static bool RayHitBox(Vector3 origin, Vector3 delta, Vector3 half, out float tHit, out Vector3 normal)
        {
            tHit = 0f;
            normal = Vector3.Up;
            float tMin = 0f, tMax = 1f;
            int hitAxis = -1;
            float hitSign = 1f;

            for (int axis = 0; axis < 3; axis++)
            {
                float o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
                float d = axis == 0 ? delta.X : axis == 1 ? delta.Y : delta.Z;
                float h = axis == 0 ? half.X : axis == 1 ? half.Y : half.Z;

                if (Math.Abs(d) < 1e-8f)
                {
                    if (o < -h || o > h)
                        return false;
                }
                else
                {
                    float inv = 1f / d;
                    float t1 = (-h - o) * inv;
                    float t2 = (h - o) * inv;
                    float sign = -1f;
                    if (t1 > t2)
                    {
                        float swap = t1;
                        t1 = t2;
                        t2 = swap;
                        sign = 1f;
                    }
                    if (t1 > tMin)
                    {
                        tMin = t1;
                        hitAxis = axis;
                        hitSign = sign;
                    }
                    if (t2 < tMax)
                        tMax = t2;
                    if (tMin > tMax)
                        return false;
                }
            }

            tHit = tMin;
            if (hitAxis == 0) normal = new Vector3(hitSign, 0, 0);
            else if (hitAxis == 1) normal = new Vector3(0, hitSign, 0);
            else if (hitAxis == 2) normal = new Vector3(0, 0, hitSign);
            else normal = delta.LengthSquared() > 1e-8f ? -Vector3.Normalize(delta) : Vector3.Up;
            return true;
        }

        static bool RayHitSphere(Vector3 origin, Vector3 delta, float radius, out float tHit, out Vector3 normal)
        {
            tHit = 0f;
            normal = Vector3.Up;
            float a = Vector3.Dot(delta, delta);
            if (a < 1e-12f)
                return false;
            float b = Vector3.Dot(origin, delta);
            float c = Vector3.Dot(origin, origin) - radius * radius;
            if (c <= 0f)
            {
                tHit = 0f;
                normal = origin.LengthSquared() > 1e-8f ? Vector3.Normalize(origin) : -Vector3.Normalize(delta);
                return true;
            }
            float disc = b * b - a * c;
            if (disc < 0f)
                return false;
            float t = (-b - (float)Math.Sqrt(disc)) / a;
            if (t < 0f || t > 1f)
                return false;
            tHit = t;
            Vector3 hit = origin + delta * t;
            normal = hit.LengthSquared() > 1e-8f ? Vector3.Normalize(hit) : Vector3.Up;
            return true;
        }

        static bool RayHitCapsule(Vector3 origin, Vector3 delta, Vector3 a, Vector3 b, float radius, out float tHit, out Vector3 normal)
        {
            tHit = float.MaxValue;
            normal = Vector3.Up;
            bool hit = false;
            float t;
            Vector3 n;
            if (RayHitSphere(origin - a, delta, radius, out t, out n) && t < tHit)
            {
                tHit = t; normal = n; hit = true;
            }
            if (RayHitSphere(origin - b, delta, radius, out t, out n) && t < tHit)
            {
                tHit = t; normal = n; hit = true;
            }
            if (RayHitCylinder(origin, delta, a, b, radius, out t, out n) && t < tHit)
            {
                tHit = t; normal = n; hit = true;
            }
            return hit;
        }

        static bool RayHitCylinder(Vector3 origin, Vector3 delta, Vector3 a, Vector3 b, float radius, out float tHit, out Vector3 normal)
        {
            tHit = float.MaxValue;
            normal = Vector3.Up;
            Vector3 axis = b - a;
            float height = axis.Length();
            if (height < 1e-6f)
                return RayHitSphere(origin - a, delta, radius, out tHit, out normal);
            Vector3 dir = axis / height;
            Vector3 rel = origin - a;
            Vector3 dPerp = delta - dir * Vector3.Dot(delta, dir);
            Vector3 rPerp = rel - dir * Vector3.Dot(rel, dir);

            bool hit = false;
            float qa = Vector3.Dot(dPerp, dPerp);
            float qb = Vector3.Dot(rPerp, dPerp);
            float qc = Vector3.Dot(rPerp, rPerp) - radius * radius;
            if (qa > 1e-10f)
            {
                float disc = qb * qb - qa * qc;
                if (disc >= 0f)
                {
                    float t = (-qb - (float)Math.Sqrt(disc)) / qa;
                    if (t >= 0f && t <= 1f)
                    {
                        Vector3 p = origin + delta * t;
                        float proj = Vector3.Dot(p - a, dir);
                        if (proj >= 0f && proj <= height)
                        {
                            tHit = t;
                            Vector3 radial = p - (a + dir * proj);
                            normal = radial.LengthSquared() > 1e-8f ? Vector3.Normalize(radial) : Vector3.Up;
                            hit = true;
                        }
                    }
                }
            }
            float denom = Vector3.Dot(delta, dir);
            if (Math.Abs(denom) > 1e-8f)
            {
                for (int cap = 0; cap < 2; cap++)
                {
                    Vector3 center = cap == 0 ? a : b;
                    float t = Vector3.Dot(center - origin, dir) / denom;
                    if (t >= 0f && t <= 1f && t < tHit)
                    {
                        Vector3 p = origin + delta * t;
                        if ((p - center).LengthSquared() <= radius * radius)
                        {
                            tHit = t;
                            normal = cap == 0 ? -dir : dir;
                            hit = true;
                        }
                    }
                }
            }
            return hit;
        }

        static bool PrimitivesOverlap(in Primitive a, Matrix worldA, in Primitive b, Matrix worldB)
        {
            Matrix fullA = a.Transform * worldA;
            Matrix fullB = b.Transform * worldB;

            if (a.Kind == ShapeType.Sphere && b.Kind == ShapeType.Sphere)
            {
                float sum = a.Radius + b.Radius;
                return Vector3.DistanceSquared(fullA.Translation, fullB.Translation) <= sum * sum;
            }
            if (a.Kind == ShapeType.Sphere && b.Kind == ShapeType.Box)
                return SphereBoxOverlap(fullA.Translation, a.Radius, b.HalfExtents, fullB);
            if (a.Kind == ShapeType.Box && b.Kind == ShapeType.Sphere)
                return SphereBoxOverlap(fullB.Translation, b.Radius, a.HalfExtents, fullA);
            if (a.Kind == ShapeType.Box && b.Kind == ShapeType.Box)
                return BoxBoxOverlap(a.HalfExtents, fullA, b.HalfExtents, fullB);

            return GjkOverlap(in a, fullA, in b, fullB);
        }

        static bool SphereBoxOverlap(Vector3 sphereCenter, float radius, Vector3 halfExtents, Matrix boxTransform)
        {
            Vector3 local = Vector3.Transform(sphereCenter, Matrix.Invert(boxTransform));
            Vector3 closest = Vector3.Clamp(local, -halfExtents, halfExtents);
            return Vector3.DistanceSquared(local, closest) <= radius * radius;
        }

        static bool BoxBoxOverlap(Vector3 halfA, Matrix matrixA, Vector3 halfB, Matrix matrixB)
        {
            Vector3 ax = new Vector3(matrixA.M11, matrixA.M12, matrixA.M13);
            Vector3 ay = new Vector3(matrixA.M21, matrixA.M22, matrixA.M23);
            Vector3 az = new Vector3(matrixA.M31, matrixA.M32, matrixA.M33);
            Vector3 bx = new Vector3(matrixB.M11, matrixB.M12, matrixB.M13);
            Vector3 by = new Vector3(matrixB.M21, matrixB.M22, matrixB.M23);
            Vector3 bz = new Vector3(matrixB.M31, matrixB.M32, matrixB.M33);

            Vector3 delta = matrixB.Translation - matrixA.Translation;

            if (SeparatedOn(ax, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(ay, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(az, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(bx, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(by, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(bz, delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;

            if (SeparatedOn(Vector3.Cross(ax, bx), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(ax, by), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(ax, bz), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(ay, bx), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(ay, by), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(ay, bz), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(az, bx), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(az, by), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            if (SeparatedOn(Vector3.Cross(az, bz), delta, halfA, ax, ay, az, halfB, bx, by, bz)) return false;
            return true;
        }

        static bool SeparatedOn(Vector3 axis, Vector3 delta, Vector3 halfA, Vector3 ax, Vector3 ay, Vector3 az, Vector3 halfB, Vector3 bx, Vector3 by, Vector3 bz)
        {
            if (axis.LengthSquared() < 1e-8f)
                return false;
            float distance = Math.Abs(Vector3.Dot(delta, axis));
            float projA = Math.Abs(Vector3.Dot(ax, axis)) * halfA.X + Math.Abs(Vector3.Dot(ay, axis)) * halfA.Y + Math.Abs(Vector3.Dot(az, axis)) * halfA.Z;
            float projB = Math.Abs(Vector3.Dot(bx, axis)) * halfB.X + Math.Abs(Vector3.Dot(by, axis)) * halfB.Y + Math.Abs(Vector3.Dot(bz, axis)) * halfB.Z;
            return distance > projA + projB;
        }

        static Vector3 SupportWorld(in Primitive primitive, Matrix world, Vector3 direction)
        {
            Vector3 localDir = new Vector3(
                direction.X * world.M11 + direction.Y * world.M12 + direction.Z * world.M13,
                direction.X * world.M21 + direction.Y * world.M22 + direction.Z * world.M23,
                direction.X * world.M31 + direction.Y * world.M32 + direction.Z * world.M33);
            Vector3 localPoint;

            if (primitive.Kind == ShapeType.Box)
            {
                localPoint = new Vector3(
                    localDir.X >= 0 ? primitive.HalfExtents.X : -primitive.HalfExtents.X,
                    localDir.Y >= 0 ? primitive.HalfExtents.Y : -primitive.HalfExtents.Y,
                    localDir.Z >= 0 ? primitive.HalfExtents.Z : -primitive.HalfExtents.Z);
            }
            else if (primitive.Kind == ShapeType.Sphere)
            {
                float len = localDir.Length();
                localPoint = len > 1e-7f ? localDir * (primitive.Radius / len) : new Vector3(primitive.Radius, 0, 0);
            }
            else if (primitive.Kind == ShapeType.Capsule)
            {
                Vector3 end = Vector3.Dot(primitive.PointA, localDir) >= Vector3.Dot(primitive.PointB, localDir) ? primitive.PointA : primitive.PointB;
                float len = localDir.Length();
                localPoint = end + (len > 1e-7f ? localDir * (primitive.Radius / len) : Vector3.Zero);
            }
            else if (primitive.Kind == ShapeType.Cylinder)
            {
                Vector3 axis = primitive.PointB - primitive.PointA;
                float axisLen = axis.Length();
                Vector3 axisDir = axisLen > 1e-6f ? axis / axisLen : Vector3.Up;
                Vector3 end = Vector3.Dot(primitive.PointA, localDir) >= Vector3.Dot(primitive.PointB, localDir) ? primitive.PointA : primitive.PointB;
                Vector3 radial = localDir - axisDir * Vector3.Dot(localDir, axisDir);
                float radialLen = radial.Length();
                localPoint = end + (radialLen > 1e-7f ? radial * (primitive.Radius / radialLen) : Vector3.Zero);
            }
            else if (primitive.Kind == ShapeType.ConvexVertices && primitive.Vertices != null && primitive.Vertices.Length > 0)
            {
                localPoint = primitive.Vertices[0];
                float best = Vector3.Dot(localPoint, localDir);
                for (int i = 1; i < primitive.Vertices.Length; i++)
                {
                    float dot = Vector3.Dot(primitive.Vertices[i], localDir);
                    if (dot > best)
                    {
                        best = dot;
                        localPoint = primitive.Vertices[i];
                    }
                }
            }
            else
            {
                localPoint = Vector3.Zero;
            }
            return Vector3.Transform(localPoint, world);
        }

        /// <summary>Gilbert-Johnson-Keerthi convex overlap test.</summary>
        static bool GjkOverlap(in Primitive a, Matrix worldA, in Primitive b, Matrix worldB)
        {
            Vector3 direction = worldA.Translation - worldB.Translation;
            if (direction.LengthSquared() < 1e-8f)
                direction = Vector3.UnitX;

            Vector3 s0 = SupportWorld(in a, worldA, direction) - SupportWorld(in b, worldB, -direction);
            Vector3 s1 = Vector3.Zero, s2 = Vector3.Zero, s3 = Vector3.Zero;
            int count = 1;
            direction = -s0;

            for (int iter = 0; iter < 32; iter++)
            {
                if (direction.LengthSquared() < 1e-10f)
                    return true;
                Vector3 next = SupportWorld(in a, worldA, direction) - SupportWorld(in b, worldB, -direction);
                if (Vector3.Dot(next, direction) < 0f)
                    return false;

                if (count == 1)
                {
                    s1 = s0; s0 = next; count = 2;
                    Vector3 ab = s1 - s0;
                    Vector3 ao = -s0;
                    if (Vector3.Dot(ab, ao) > 0f)
                        direction = Vector3.Cross(Vector3.Cross(ab, ao), ab);
                    else
                    {
                        count = 1;
                        direction = ao;
                    }
                }
                else if (count == 2)
                {
                    s2 = s1; s1 = s0; s0 = next; count = 3;
                    UpdateTriangle(ref s0, ref s1, ref s2, ref count, ref direction);
                }
                else
                {
                    s3 = s2; s2 = s1; s1 = s0; s0 = next; count = 4;
                    if (UpdateTetrahedron(ref s0, ref s1, ref s2, ref s3, ref count, ref direction))
                        return true;
                }
            }
            return false;
        }

        static void UpdateTriangle(ref Vector3 a, ref Vector3 b, ref Vector3 c, ref int count, ref Vector3 direction)
        {
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 ao = -a;
            Vector3 abc = Vector3.Cross(ab, ac);

            if (Vector3.Dot(Vector3.Cross(abc, ac), ao) > 0f)
            {
                if (Vector3.Dot(ac, ao) > 0f)
                {
                    b = c; count = 2;
                    direction = Vector3.Cross(Vector3.Cross(ac, ao), ac);
                }
                else if (Vector3.Dot(ab, ao) > 0f)
                {
                    count = 2;
                    direction = Vector3.Cross(Vector3.Cross(ab, ao), ab);
                }
                else
                {
                    count = 1;
                    direction = ao;
                }
            }
            else if (Vector3.Dot(Vector3.Cross(ab, abc), ao) > 0f)
            {
                if (Vector3.Dot(ab, ao) > 0f)
                {
                    count = 2;
                    direction = Vector3.Cross(Vector3.Cross(ab, ao), ab);
                }
                else
                {
                    count = 1;
                    direction = ao;
                }
            }
            else if (Vector3.Dot(abc, ao) > 0f)
            {
                direction = abc;
            }
            else
            {
                Vector3 swap = b; b = c; c = swap;
                direction = -abc;
            }
        }

        static bool UpdateTetrahedron(ref Vector3 a, ref Vector3 b, ref Vector3 c, ref Vector3 d, ref int count, ref Vector3 direction)
        {
            Vector3 ab = b - a;
            Vector3 ac = c - a;
            Vector3 ad = d - a;
            Vector3 ao = -a;

            Vector3 abc = Vector3.Cross(ab, ac);
            Vector3 acd = Vector3.Cross(ac, ad);
            Vector3 adb = Vector3.Cross(ad, ab);

            if (Vector3.Dot(abc, ao) > 0f)
            {
                count = 3;
                UpdateTriangle(ref a, ref b, ref c, ref count, ref direction);
                return false;
            }
            if (Vector3.Dot(acd, ao) > 0f)
            {
                b = c; c = d; count = 3;
                UpdateTriangle(ref a, ref b, ref c, ref count, ref direction);
                return false;
            }
            if (Vector3.Dot(adb, ao) > 0f)
            {
                c = b; b = d; count = 3;
                UpdateTriangle(ref a, ref b, ref c, ref count, ref direction);
                return false;
            }
            return true;
        }
    }
}
