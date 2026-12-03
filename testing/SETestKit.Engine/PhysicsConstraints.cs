using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using BepuPhysics;
using BepuPhysics.Constraints;
using VRageMath;
using Matrix = VRageMath.Matrix;
using Quaternion = VRageMath.Quaternion;
using Vector3 = VRageMath.Vector3;
using Vector4 = VRageMath.Vector4;
using NumVector3 = System.Numerics.Vector3;
using NumQuaternion = System.Numerics.Quaternion;

namespace SETestKit.Testing
{
    /// <summary>Joints, motors, malleable and breakable wrappers, and wheel suspensions via BepuPhysics.</summary>
    public static unsafe partial class Physics
    {
        sealed class MotorData
        {
            public IntPtr At;
            public float VelocityTarget;
            public float MinForce = -1e6f;
            public float MaxForce = 1e6f;
            public float Tau = 1f;
            public bool ConstantRecoveryVelocity;
            public int Version = 1;
        }

        abstract class ConstraintDataBase
        {
            public IntPtr At;
            public int Version = 1;
            public float MaxLinearImpulse = float.MaxValue;
            public float MaxAngularImpulse = float.MaxValue;
            public float BreachImpulse = float.MaxValue;
            public float InertiaStabilizationFactor;

            public virtual int ComputeVersion() { return Version; }
        }

        sealed class FixedData : ConstraintDataBase
        {
            public Matrix PivotA = Matrix.Identity;
            public Matrix PivotB = Matrix.Identity;
        }

        sealed class MalleableData : ConstraintDataBase
        {
            public IntPtr Inner;
            public float Strength = 1f;

            public override int ComputeVersion()
            {
                ConstraintDataBase inner;
                return Version + (ConstraintDatas.TryGetValue(Inner, out inner) ? inner.ComputeVersion() : 0);
            }
        }

        sealed class BreakableData : ConstraintDataBase
        {
            public IntPtr Inner;
            public float Threshold = float.MaxValue;
            public bool RemoveFromWorldOnBreak;
            public bool ReapplyVelocityOnBreak;
            public bool IsBroken = false;

            public override int ComputeVersion()
            {
                ConstraintDataBase inner;
                return Version + (ConstraintDatas.TryGetValue(Inner, out inner) ? inner.ComputeVersion() : 0);
            }
        }

        sealed class BallSocketData : ConstraintDataBase
        {
            public Vector3 PivotA, PivotB;
        }

        sealed class HingeData : ConstraintDataBase
        {
            public Vector3 PivotA, PivotB;
            public Vector3 AxisA = Vector3.Up, AxisB = Vector3.Up;
        }

        sealed class LimitedHingeData : ConstraintDataBase
        {
            public Vector3 PivotA, PivotB;
            public Vector3 AxisA = Vector3.Up, AxisB = Vector3.Up;
            public Vector3 AxisAPerp = Vector3.Forward, AxisBPerp = Vector3.Forward;
            public IntPtr Motor;
            public bool MotorEnabled;
            public float TargetAngle;
            public float MaxFrictionTorque;
            public float MinLimit = float.NegativeInfinity;
            public float MaxLimit = float.PositiveInfinity;
            public bool LimitsEnabled;

            public override int ComputeVersion()
            {
                MotorData motor;
                return Version + (Motors.TryGetValue(Motor, out motor) ? motor.Version : 0);
            }
        }

        sealed class PrismaticData : ConstraintDataBase
        {
            public Vector3 PivotA, PivotB;
            public Vector3 AxisA = Vector3.Up, AxisB = Vector3.Up;
            public Vector3 AxisAPerp = Vector3.Forward, AxisBPerp = Vector3.Forward;
            public float MinLimit = float.NegativeInfinity;
            public float MaxLimit = float.PositiveInfinity;
            public float MaxFrictionForce;
            public float TargetPosition;
            public IntPtr Motor;
            public bool MotorEnabled;

            public override int ComputeVersion()
            {
                MotorData motor;
                return Version + (Motors.TryGetValue(Motor, out motor) ? motor.Version : 0);
            }
        }

        sealed class WheelData : ConstraintDataBase
        {
            public Vector3 PivotA, PivotB;
            public Vector3 AxleA = Vector3.Up, AxleB = Vector3.Up;
            public Vector3 SuspensionAxisB = Vector3.Forward;
            public Vector3 SteeringAxisB = Vector3.Forward;
            public float SteeringAngle;
            public float SuspensionMinLimit = -0.5f;
            public float SuspensionMaxLimit = 0.5f;
            public float SuspensionStrength = 0.5f;
            public float SuspensionDamping = 0.7f;
            public bool FrictionEnabled;
            public float MaxFrictionTorque;
            public bool LimitsEnabled;
            public float AngleMin = float.NegativeInfinity;
            public float AngleMax = float.PositiveInfinity;
        }

        sealed class ConstraintRecord
        {
            public IntPtr At;
            public IntPtr EntityA;
            public IntPtr EntityB;
            public IntPtr Data;
            public IntPtr World;
            public int Priority;
            public bool InWorld;
            public bool Enabled = true;
            public bool WantRuntime;
            public ulong UserData;
            public float CurrentAngle;
            public float PreviousTargetAngle;
            public byte IsInitialized;
            public bool HasAngleSample;
            public readonly List<ConstraintHandle> Handles = new List<ConstraintHandle>();
            public int SyncedVersion = -1;
            public BodyHandle SyncedHandleA;
            public BodyHandle SyncedHandleB;
            public bool SyncedActive;
        }

        static readonly ConcurrentDictionary<IntPtr, MotorData> Motors = new ConcurrentDictionary<IntPtr, MotorData>();
        static readonly ConcurrentDictionary<IntPtr, ConstraintDataBase> ConstraintDatas = new ConcurrentDictionary<IntPtr, ConstraintDataBase>();
        static readonly ConcurrentDictionary<IntPtr, ConstraintRecord> Constraints = new ConcurrentDictionary<IntPtr, ConstraintRecord>();

        static T RegisterConstraintData<T>(T data) where T : ConstraintDataBase
        {
            data.At = Memory.New();
            ConstraintDatas[data.At] = data;
            return data;
        }

        // ---- simulation constraint synchronization

        static void ClearConstraintHandles(SimulationState state, ConstraintRecord record)
        {
            if (state != null)
            {
                for (int i = 0; i < record.Handles.Count; i++)
                    if (state.Sim.Solver.ConstraintExists(record.Handles[i]))
                        state.Sim.Solver.Remove(record.Handles[i]);
            }
            record.Handles.Clear();
            record.SyncedActive = false;
            record.SyncedVersion = -1;
        }

        static void ClearAllConstraintHandles(WorldState world)
        {
            for (int i = 0; i < world.Constraints.Count; i++)
            {
                world.Constraints[i].Handles.Clear();
                world.Constraints[i].SyncedActive = false;
                world.Constraints[i].SyncedVersion = -1;
            }
        }

        static void DetachConstraintsForBody(WorldState world, SimulationState state, Body body)
        {
            for (int i = 0; i < world.Constraints.Count; i++)
            {
                ConstraintRecord record = world.Constraints[i];
                if (record.EntityA == body.At || record.EntityB == body.At)
                    ClearConstraintHandles(state, record);
            }
        }

        static void SyncConstraintsToSimulation(WorldState world, SimulationState state)
        {
            for (int i = 0; i < world.Constraints.Count; i++)
            {
                ConstraintRecord record = world.Constraints[i];
                if (!record.InWorld || !record.Enabled)
                {
                    if (record.Handles.Count > 0)
                        ClearConstraintHandles(state, record);
                    continue;
                }

                Body bodyA, bodyB;
                if (!Bodies.TryGetValue(record.EntityA, out bodyA) || !Bodies.TryGetValue(record.EntityB, out bodyB) || bodyA == bodyB)
                {
                    if (record.Handles.Count > 0)
                        ClearConstraintHandles(state, record);
                    continue;
                }
                if (bodyA.Kind == Motion.Fixed && bodyB.Kind == Motion.Fixed)
                {
                    if (record.Handles.Count > 0)
                        ClearConstraintHandles(state, record);
                    continue;
                }
                if (bodyA.Sim == null || !bodyA.Sim.InSim || bodyA.Sim.IsStatic ||
                    bodyB.Sim == null || !bodyB.Sim.InSim || bodyB.Sim.IsStatic)
                {
                    if (record.Handles.Count > 0)
                        ClearConstraintHandles(state, record);
                    continue;
                }

                ConstraintDataBase data;
                if (!ConstraintDatas.TryGetValue(record.Data, out data))
                    continue;

                int version = data.ComputeVersion();
                if (record.SyncedActive && record.SyncedVersion == version &&
                    record.SyncedHandleA.Value == bodyA.Sim.BodyHandle.Value &&
                    record.SyncedHandleB.Value == bodyB.Sim.BodyHandle.Value)
                    continue;

                ClearConstraintHandles(state, record);
                AddBepuConstraints(state, record, bodyA, bodyB, data, 1f);
                record.SyncedVersion = version;
                record.SyncedHandleA = bodyA.Sim.BodyHandle;
                record.SyncedHandleB = bodyB.Sim.BodyHandle;
                record.SyncedActive = true;
            }
        }

        static void AddBepuConstraints(SimulationState state, ConstraintRecord record, Body bodyA, Body bodyB, ConstraintDataBase data, float strengthScale)
        {
            if (data is MalleableData malleable)
            {
                ConstraintDataBase inner;
                if (ConstraintDatas.TryGetValue(malleable.Inner, out inner))
                    AddBepuConstraints(state, record, bodyA, bodyB, inner, strengthScale * Math.Clamp(malleable.Strength, 1e-4f, 1f));
                return;
            }
            if (data is BreakableData breakable)
            {
                if (breakable.IsBroken)
                    return;
                ConstraintDataBase inner;
                if (ConstraintDatas.TryGetValue(breakable.Inner, out inner))
                    AddBepuConstraints(state, record, bodyA, bodyB, inner, strengthScale);
                return;
            }

            BodyHandle handleA = bodyA.Sim.BodyHandle;
            BodyHandle handleB = bodyB.Sim.BodyHandle;

            if (data is FixedData fixedData)
            {
                Matrix rotA = Matrix.Normalize(fixedData.PivotA.GetOrientation());
                Matrix rotB = Matrix.Normalize(fixedData.PivotB.GetOrientation());
                Matrix localMatrix = Matrix.Transpose(rotB) * rotA;
                Quaternion localRot = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(localMatrix));
                Vector3 offsetA = fixedData.PivotA.Translation - bodyA.CenterOfMass;
                Vector3 offsetB = fixedData.PivotB.Translation - bodyB.CenterOfMass;
                Vector3 localOffset = offsetA - Vector3.Transform(offsetB, localRot);

                float frequency = strengthScale >= 0.99f ? 30f : Math.Clamp(3f + 27f * (float)Math.Pow(strengthScale, 0.35), 3f, 30f);
                var weld = new Weld
                {
                    LocalOffset = ToNum(localOffset),
                    LocalOrientation = ToNum(localRot),
                    SpringSettings = new SpringSettings(frequency, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, weld));
                return;
            }

            if (data is BallSocketData ball)
            {
                var desc = new BallSocket
                {
                    LocalOffsetA = ToNum(ball.PivotA - bodyA.CenterOfMass),
                    LocalOffsetB = ToNum(ball.PivotB - bodyB.CenterOfMass),
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, desc));
                return;
            }

            if (data is HingeData hinge)
            {
                var desc = new Hinge
                {
                    LocalOffsetA = ToNum(hinge.PivotA - bodyA.CenterOfMass),
                    LocalOffsetB = ToNum(hinge.PivotB - bodyB.CenterOfMass),
                    LocalHingeAxisA = ToNum(SafeNormalize(hinge.AxisA, Vector3.Up)),
                    LocalHingeAxisB = ToNum(SafeNormalize(hinge.AxisB, Vector3.Up)),
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, desc));
                return;
            }

            if (data is LimitedHingeData limited)
            {
                Vector3 axisA = SafeNormalize(limited.AxisA, Vector3.Up);
                Vector3 axisB = SafeNormalize(limited.AxisB, Vector3.Up);
                var hingeDesc = new Hinge
                {
                    LocalOffsetA = ToNum(limited.PivotA - bodyA.CenterOfMass),
                    LocalOffsetB = ToNum(limited.PivotB - bodyB.CenterOfMass),
                    LocalHingeAxisA = ToNum(axisA),
                    LocalHingeAxisB = ToNum(axisB),
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, hingeDesc));

                MotorData motor;
                if (limited.MotorEnabled && Motors.TryGetValue(limited.Motor, out motor))
                {
                    float maxForce = Math.Max(Math.Abs(motor.MaxForce), Math.Abs(motor.MinForce));
                    if (maxForce > 0f)
                    {
                        var motorDesc = new AngularAxisMotor
                        {
                            LocalAxisA = ToNum(axisA),
                            TargetVelocity = motor.VelocityTarget,
                            Settings = new MotorSettings(maxForce, 0.001f),
                        };
                        record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, motorDesc));
                    }
                }
                else if (limited.MaxFrictionTorque > 0f)
                {
                    var brakeDesc = new AngularAxisMotor
                    {
                        LocalAxisA = ToNum(axisA),
                        TargetVelocity = 0f,
                        Settings = new MotorSettings(limited.MaxFrictionTorque, 0.001f),
                    };
                    record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, brakeDesc));
                }

                if (limited.LimitsEnabled && !float.IsInfinity(limited.MinLimit) && !float.IsInfinity(limited.MaxLimit))
                {
                    float range = limited.MaxLimit - limited.MinLimit;
                    if (range < VRageMath.MathHelper.TwoPi - 0.02f)
                    {
                        Quaternion basisA = BuildTwistBasis(-axisA, limited.AxisAPerp);
                        Quaternion basisB = BuildTwistBasis(-axisB, limited.AxisBPerp);
                        if (range <= 1e-4f)
                        {
                            float target = WrapRadians(limited.MinLimit);
                            var servo = new TwistServo
                            {
                                LocalBasisA = ToNum(basisA),
                                LocalBasisB = ToNum(basisB),
                                TargetAngle = target,
                                ServoSettings = ServoSettings.Default,
                                SpringSettings = new SpringSettings(30f, 1f),
                            };
                            record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, servo));
                        }
                        else
                        {
                            float mid = (limited.MinLimit + limited.MaxLimit) * 0.5f;
                            float half = range * 0.5f;
                            // Rotate the first basis by the midpoint around its twist axis so symmetric bounds cover the limit range.
                            Quaternion shiftedBasisA = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(-axisA, mid) * basisA);
                            var limitDesc = new TwistLimit
                            {
                                LocalBasisA = ToNum(shiftedBasisA),
                                LocalBasisB = ToNum(basisB),
                                MinimumAngle = -half,
                                MaximumAngle = half,
                                SpringSettings = new SpringSettings(30f, 1f),
                            };
                            record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, limitDesc));
                        }
                    }
                }
                return;
            }

            if (data is WheelData wheel)
            {
                Vector3 axleA = SafeNormalize(wheel.AxleA, Vector3.Up);
                Vector3 axleB = SafeNormalize(wheel.AxleB, Vector3.Up);
                Vector3 suspensionAxisB = SafeNormalize(wheel.SuspensionAxisB, Vector3.Forward);
                Vector3 steeringAxisB = SafeNormalize(wheel.SteeringAxisB, suspensionAxisB);
                Vector3 steeredAxleB = SafeNormalize(Vector3.Transform(axleB, Quaternion.CreateFromAxisAngle(steeringAxisB, wheel.SteeringAngle)), axleB);

                Vector3 offsetA = wheel.PivotA - bodyA.CenterOfMass;
                Vector3 offsetB = wheel.PivotB - bodyB.CenterOfMass;

                // Keep wheel center on chassis suspension strut line.
                var lineServo = new PointOnLineServo
                {
                    LocalOffsetA = ToNum(offsetB),
                    LocalOffsetB = ToNum(offsetA),
                    LocalDirection = ToNum(suspensionAxisB),
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleB, handleA, lineServo));

                // Suspension travel limits along suspension axis in chassis space.
                float minLimit = Math.Min(wheel.SuspensionMinLimit, wheel.SuspensionMaxLimit);
                float maxLimit = Math.Max(wheel.SuspensionMinLimit, wheel.SuspensionMaxLimit);
                var travelLimit = new LinearAxisLimit
                {
                    LocalOffsetA = ToNum(offsetB),
                    LocalOffsetB = ToNum(offsetA),
                    LocalAxis = ToNum(suspensionAxisB),
                    MinimumOffset = minLimit,
                    MaximumOffset = maxLimit,
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleB, handleA, travelLimit));

                // Suspension spring pulling wheel toward neutral height offset 0.
                float springFrequency = Math.Clamp(2f + 10f * wheel.SuspensionStrength, 1.5f, 18f);
                float springDamping = Math.Clamp(wheel.SuspensionDamping, 0.4f, 1.5f);
                var suspensionSpring = new LinearAxisServo
                {
                    LocalOffsetA = ToNum(offsetB),
                    LocalOffsetB = ToNum(offsetA),
                    LocalPlaneNormal = ToNum(suspensionAxisB),
                    TargetOffset = 0f,
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = new SpringSettings(springFrequency, springDamping),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleB, handleA, suspensionSpring));

                // Align wheel spin axis with steered axle while allowing wheel spin.
                var axleHinge = new AngularHinge
                {
                    LocalHingeAxisA = ToNum(axleA),
                    LocalHingeAxisB = ToNum(steeredAxleB),
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, axleHinge));

                if (wheel.LimitsEnabled)
                {
                    var brake = new AngularAxisMotor
                    {
                        LocalAxisA = ToNum(axleA),
                        TargetVelocity = 0f,
                        Settings = new MotorSettings(Math.Max(wheel.MaxFrictionTorque * 20f, 1e6f), 0.001f),
                    };
                    record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, brake));
                }
                else if (wheel.FrictionEnabled && wheel.MaxFrictionTorque > 0f)
                {
                    var friction = new AngularAxisMotor
                    {
                        LocalAxisA = ToNum(axleA),
                        TargetVelocity = 0f,
                        Settings = new MotorSettings(wheel.MaxFrictionTorque, 0.01f),
                    };
                    record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, friction));
                }
                return;
            }

            if (data is PrismaticData prismatic)
            {
                Vector3 axisA = SafeNormalize(prismatic.AxisA, Vector3.Up);
                Vector3 offsetA = prismatic.PivotA - bodyA.CenterOfMass;
                Vector3 offsetB = prismatic.PivotB - bodyB.CenterOfMass;
                var lineServo = new PointOnLineServo
                {
                    LocalOffsetA = ToNum(offsetA),
                    LocalOffsetB = ToNum(offsetB),
                    LocalDirection = ToNum(axisA),
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, lineServo));

                Quaternion basisA = BuildTwistBasis(axisA, prismatic.AxisAPerp);
                Quaternion basisB = BuildTwistBasis(SafeNormalize(prismatic.AxisB, Vector3.Up), prismatic.AxisBPerp);
                Quaternion relRot = Quaternion.Normalize(Quaternion.Conjugate(basisB) * basisA);
                var angLock = new AngularServo
                {
                    TargetRelativeRotationLocalA = ToNum(relRot),
                    ServoSettings = ServoSettings.Default,
                    SpringSettings = new SpringSettings(30f, 1f),
                };
                record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, angLock));

                if (!float.IsInfinity(prismatic.MinLimit) && !float.IsInfinity(prismatic.MaxLimit))
                {
                    var linearLimit = new LinearAxisLimit
                    {
                        LocalOffsetA = ToNum(offsetA),
                        LocalOffsetB = ToNum(offsetB),
                        LocalAxis = ToNum(axisA),
                        MinimumOffset = Math.Min(prismatic.MinLimit, prismatic.MaxLimit),
                        MaximumOffset = Math.Max(prismatic.MinLimit, prismatic.MaxLimit),
                        SpringSettings = new SpringSettings(30f, 1f),
                    };
                    record.Handles.Add(state.Sim.Solver.Add(handleA, handleB, linearLimit));
                }
            }
        }

        static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            return lenSq > 1e-10f ? v / (float)Math.Sqrt(lenSq) : fallback;
        }

        static Quaternion BuildTwistBasis(Vector3 twistAxisZ, Vector3 measureAxisX)
        {
            Vector3 z = SafeNormalize(twistAxisZ, Vector3.UnitZ);
            Vector3 x = measureAxisX - z * Vector3.Dot(measureAxisX, z);
            if (x.LengthSquared() < 1e-8f)
                x = Math.Abs(z.X) < 0.9f ? Vector3.Cross(z, Vector3.UnitX) : Vector3.Cross(z, Vector3.UnitY);
            x = SafeNormalize(x, Vector3.UnitX);
            Vector3 y = SafeNormalize(Vector3.Cross(z, x), Vector3.UnitY);
            // Rows of rotation matrix are local X, Y, Z expressed in body space.
            Matrix basis = new Matrix(
                x.X, x.Y, x.Z, 0,
                y.X, y.Y, y.Z, 0,
                z.X, z.Y, z.Z, 0,
                0, 0, 0, 1);
            return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
        }

        static float WrapRadians(float angle)
        {
            while (angle > VRageMath.MathHelper.Pi) angle -= VRageMath.MathHelper.TwoPi;
            while (angle < -VRageMath.MathHelper.Pi) angle += VRageMath.MathHelper.TwoPi;
            return angle;
        }

        static float MeasureHingeAngle(Body bodyA, Body bodyB, Vector3 axisALocal, Vector3 perpALocal, Vector3 perpBLocal)
        {
            Vector3 aAxis = SafeNormalize(Vector3.Transform(axisALocal, bodyA.Turn), Vector3.Up);
            Vector3 aPerp = SafeNormalize(Vector3.Transform(perpALocal, bodyA.Turn), Vector3.Forward);
            Vector3 bPerp = SafeNormalize(Vector3.Transform(perpBLocal, bodyB.Turn), Vector3.Forward);
            // Project the second perpendicular onto the plane of the hinge axis.
            bPerp -= aAxis * Vector3.Dot(bPerp, aAxis);
            if (bPerp.LengthSquared() < 1e-8f)
                return 0f;
            bPerp.Normalize();
            float sin = -Vector3.Dot(Vector3.Cross(aPerp, bPerp), aAxis);
            float cos = Vector3.Dot(aPerp, bPerp);
            return (float)Math.Atan2(sin, cos);
        }

        static void UpdateConstraintRuntime(WorldState world)
        {
            for (int i = 0; i < world.Constraints.Count; i++)
            {
                ConstraintRecord record = world.Constraints[i];
                if (!record.InWorld)
                    continue;
                Body bodyA, bodyB;
                if (!Bodies.TryGetValue(record.EntityA, out bodyA) || !Bodies.TryGetValue(record.EntityB, out bodyB))
                    continue;
                ConstraintDataBase data = UnwrapConstraintData(record.Data);
                if (data is LimitedHingeData limited)
                {
                    float wrapped = MeasureHingeAngle(bodyA, bodyB, limited.AxisA, limited.AxisAPerp, limited.AxisBPerp);
                    if (!record.HasAngleSample)
                    {
                        record.CurrentAngle = wrapped;
                        record.HasAngleSample = true;
                    }
                    else
                    {
                        float delta = WrapRadians(wrapped - WrapRadians(record.CurrentAngle));
                        record.CurrentAngle += delta;
                    }
                }
                else if (data is WheelData wheel)
                {
                    Vector3 perpA = Math.Abs(wheel.AxleA.X) < 0.9f ? Vector3.Cross(wheel.AxleA, Vector3.UnitX) : Vector3.Cross(wheel.AxleA, Vector3.UnitY);
                    Vector3 perpB = Math.Abs(wheel.AxleB.X) < 0.9f ? Vector3.Cross(wheel.AxleB, Vector3.UnitX) : Vector3.Cross(wheel.AxleB, Vector3.UnitY);
                    float wrapped = MeasureHingeAngle(bodyB, bodyA, wheel.AxleB, perpB, perpA);
                    if (!record.HasAngleSample)
                    {
                        record.CurrentAngle = wrapped;
                        record.HasAngleSample = true;
                    }
                    else
                    {
                        float delta = WrapRadians(wrapped - WrapRadians(record.CurrentAngle));
                        record.CurrentAngle += delta;
                    }
                }
            }
        }

        static ConstraintDataBase UnwrapConstraintData(IntPtr handle)
        {
            ConstraintDataBase data;
            while (ConstraintDatas.TryGetValue(handle, out data))
            {
                if (data is MalleableData m) { handle = m.Inner; continue; }
                if (data is BreakableData b) { handle = b.Inner; continue; }
                return data;
            }
            return null;
        }

        // ---- HkConstraint & HkWorld constraint native methods

        public static IntPtr HkConstraint_Create(IntPtr entityA, IntPtr entityB, IntPtr data, int priority)
        {
            var record = new ConstraintRecord
            {
                At = Memory.New(),
                EntityA = entityA,
                EntityB = entityB,
                Data = data,
                Priority = priority,
                Enabled = true,
            };
            Constraints[record.At] = record;
            return record.At;
        }

        public static void HkWorld_AddConstraint(IntPtr world, IntPtr constraintHandle)
        {
            ConstraintRecord record;
            if (!Constraints.TryGetValue(constraintHandle, out record) || record.InWorld)
                return;
            WorldState state = WorldOf(world);
            record.World = world;
            record.InWorld = true;
            state.Constraints.Add(record);
            Body bodyA, bodyB;
            if (Bodies.TryGetValue(record.EntityA, out bodyA))
                bodyA.ConstraintCount++;
            if (Bodies.TryGetValue(record.EntityB, out bodyB))
                bodyB.ConstraintCount++;
        }

        public static void HkWorld_RemoveConstraint(IntPtr world, IntPtr constraintHandle)
        {
            ConstraintRecord record;
            if (!Constraints.TryGetValue(constraintHandle, out record) || !record.InWorld)
                return;
            WorldState state;
            if (Worlds.TryGetValue(record.World, out state))
            {
                ClearConstraintHandles(state.Simulation, record);
                state.Constraints.Remove(record);
            }
            Body bodyA, bodyB;
            if (Bodies.TryGetValue(record.EntityA, out bodyA) && bodyA.ConstraintCount > 0)
                bodyA.ConstraintCount--;
            if (Bodies.TryGetValue(record.EntityB, out bodyB) && bodyB.ConstraintCount > 0)
                bodyB.ConstraintCount--;
            record.InWorld = false;
            record.World = IntPtr.Zero;
        }

        public static int HkWorld_GetConstraintCount(IntPtr world)
        {
            WorldState state;
            return Worlds.TryGetValue(world, out state) ? state.Constraints.Count : 0;
        }

        public static bool HkConstraint_IsInWorld(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) && record.InWorld;
        }

        public static IntPtr HkConstraint_GetRigidBodyA(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) ? record.EntityA : IntPtr.Zero;
        }

        public static IntPtr HkConstraint_GetRigidBodyB(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) ? record.EntityB : IntPtr.Zero;
        }

        public static void HkConstraint_ReplaceEntity(IntPtr instance, IntPtr oldEntity, IntPtr newEntity)
        {
            ConstraintRecord record;
            if (!Constraints.TryGetValue(instance, out record))
                return;
            bool wasInWorld = record.InWorld;
            if (wasInWorld)
            {
                WorldState state;
                if (Worlds.TryGetValue(record.World, out state))
                    ClearConstraintHandles(state.Simulation, record);
                Body oldBody, newBody;
                if (Bodies.TryGetValue(oldEntity, out oldBody) && oldBody.ConstraintCount > 0)
                    oldBody.ConstraintCount--;
                if (Bodies.TryGetValue(newEntity, out newBody))
                    newBody.ConstraintCount++;
            }
            if (record.EntityA == oldEntity)
                record.EntityA = newEntity;
            if (record.EntityB == oldEntity)
                record.EntityB = newEntity;
        }

        public static bool HkConstraint_GetEnabled(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) && record.Enabled;
        }

        public static void HkConstraint_SetEnabled(IntPtr instance, bool value)
        {
            ConstraintRecord record;
            if (Constraints.TryGetValue(instance, out record))
                record.Enabled = value;
        }

        public static int HkConstraint_GetPriority(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) ? record.Priority : 0;
        }

        public static void HkConstraint_SetPriority(IntPtr instance, int value)
        {
            ConstraintRecord record;
            if (Constraints.TryGetValue(instance, out record))
                record.Priority = value;
        }

        public static bool HkConstraint_GetWantRuntime(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) && record.WantRuntime;
        }

        public static void HkConstraint_SetWantRuntime(IntPtr instance, bool value)
        {
            ConstraintRecord record;
            if (Constraints.TryGetValue(instance, out record))
                record.WantRuntime = value;
        }

        public static ulong HkConstraint_GetUserData(IntPtr instance)
        {
            ConstraintRecord record;
            return Constraints.TryGetValue(instance, out record) ? record.UserData : 0;
        }

        public static void HkConstraint_SetUserData(IntPtr instance, ulong value)
        {
            ConstraintRecord record;
            if (Constraints.TryGetValue(instance, out record))
                record.UserData = value;
        }

        public static void HkConstraint_GetPivotsInWorld(IntPtr instance, out Vector3 outPivotA, out Vector3 outPivotB)
        {
            outPivotA = outPivotB = Vector3.Zero;
            ConstraintRecord record;
            Body bodyA, bodyB;
            if (!Constraints.TryGetValue(instance, out record) ||
                !Bodies.TryGetValue(record.EntityA, out bodyA) ||
                !Bodies.TryGetValue(record.EntityB, out bodyB))
                return;
            ConstraintDataBase data = UnwrapConstraintData(record.Data);
            if (data is FixedData f)
            {
                outPivotA = Vector3.Transform(f.PivotA.Translation, bodyA.Matrix);
                outPivotB = Vector3.Transform(f.PivotB.Translation, bodyB.Matrix);
            }
            else if (data is LimitedHingeData lh)
            {
                outPivotA = Vector3.Transform(lh.PivotA, bodyA.Matrix);
                outPivotB = Vector3.Transform(lh.PivotB, bodyB.Matrix);
            }
            else if (data is WheelData w)
            {
                outPivotA = Vector3.Transform(w.PivotA, bodyA.Matrix);
                outPivotB = Vector3.Transform(w.PivotB, bodyB.Matrix);
            }
            else if (data is BallSocketData bs)
            {
                outPivotA = Vector3.Transform(bs.PivotA, bodyA.Matrix);
                outPivotB = Vector3.Transform(bs.PivotB, bodyB.Matrix);
            }
            else if (data is HingeData h)
            {
                outPivotA = Vector3.Transform(h.PivotA, bodyA.Matrix);
                outPivotB = Vector3.Transform(h.PivotB, bodyB.Matrix);
            }
        }

        // ---- HkConstraintData base

        public static float HkConstraintData_GetMaximumLinearImpulse(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) ? d.MaxLinearImpulse : float.MaxValue; }
        public static void HkConstraintData_SetMaximumLinearImpulse(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d)) d.MaxLinearImpulse = value; }
        public static float HkConstraintData_GetMaximumAngularImpulse(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) ? d.MaxAngularImpulse : float.MaxValue; }
        public static void HkConstraintData_SetMaximumAngularImpulse(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d)) d.MaxAngularImpulse = value; }
        public static float HkConstraintData_GetBreachImpulse(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) ? d.BreachImpulse : float.MaxValue; }
        public static void HkConstraintData_SetBreachImpulse(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d)) d.BreachImpulse = value; }
        public static float HkConstraintData_GetInertiaStabilizationFactor(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) ? d.InertiaStabilizationFactor : 0; }
        public static void HkConstraintData_SetInertiaStabilizationFactor(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d)) d.InertiaStabilizationFactor = value; }

        // ---- HkFixedConstraintData

        public static IntPtr HkFixedConstraintData_Create() { return RegisterConstraintData(new FixedData()).At; }

        public static void HkFixedConstraintData_SetInBodySpaceInternal(IntPtr instance, Matrix pivotA, Matrix pivotB)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is FixedData f)
            {
                f.PivotA = pivotA;
                f.PivotB = pivotB;
                f.Version++;
            }
        }

        public static void HkFixedConstraintData_SetInWorldSpace(IntPtr instance, Matrix bodyATransform, Matrix bodyBTransform, Matrix pivot)
        {
            HkFixedConstraintData_SetInBodySpaceInternal(instance, pivot * Matrix.Invert(bodyATransform), pivot * Matrix.Invert(bodyBTransform));
        }

        public static bool HkFixedConstraintData_IsValid(IntPtr instance) { return ConstraintDatas.ContainsKey(instance); }

        public static bool HkFixedConstraintData_SetInertiaStabilizationFactor(IntPtr instance, float value)
        {
            HkConstraintData_SetInertiaStabilizationFactor(instance, value);
            return true;
        }

        public static bool HkFixedConstraintData_GetInertiaStabilizationFactor(IntPtr instance, out float outResult)
        {
            outResult = HkConstraintData_GetInertiaStabilizationFactor(instance);
            return true;
        }

        // ---- HkMalleableConstraintData & HkBreakableConstraintData

        public static IntPtr HkMalleableConstraintData_Create(IntPtr inner) { return RegisterConstraintData(new MalleableData { Inner = inner }).At; }

        public static float HkMalleableConstraintData_GetStrength(IntPtr instance)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is MalleableData m ? m.Strength : 1f;
        }

        public static void HkMalleableConstraintData_SetStrength(IntPtr instance, float value)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is MalleableData m)
            {
                if (Math.Abs(m.Strength - value) > 1e-6f)
                {
                    m.Strength = value;
                    m.Version++;
                }
            }
        }

        public static IntPtr HkBreakableConstraintData_Create(IntPtr inner) { return RegisterConstraintData(new BreakableData { Inner = inner }).At; }

        public static float HkBreakableConstraintData_GetThreshold(IntPtr instance)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b ? b.Threshold : float.MaxValue;
        }

        public static void HkBreakableConstraintData_SetThreshold(IntPtr instance, float value)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b)
                b.Threshold = value;
        }

        public static bool HkBreakableConstraintData_GetRemoveFromWorldOnBrake(IntPtr instance)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b && b.RemoveFromWorldOnBreak;
        }

        public static void HkBreakableConstraintData_SetRemoveFromWorldOnBrake(IntPtr instance, bool value)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b)
                b.RemoveFromWorldOnBreak = value;
        }

        public static bool HkBreakableConstraintData_GetReapplyVelocityOnBreak(IntPtr instance)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b && b.ReapplyVelocityOnBreak;
        }

        public static void HkBreakableConstraintData_SetReapplyVelocityOnBreak(IntPtr instance, bool value)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b)
                b.ReapplyVelocityOnBreak = value;
        }

        public static bool HkBreakableConstraintData_GetIsBroken(IntPtr instance, IntPtr constraint)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is BreakableData b && b.IsBroken;
        }

        // ---- HkBallAndSocketConstraintData & HkHingeConstraintData

        public static IntPtr HkBallAndSocketConstraintData_Create() { return RegisterConstraintData(new BallSocketData()).At; }

        public static void HkBallAndSocketConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is BallSocketData bs)
            {
                bs.PivotA = pivotA;
                bs.PivotB = pivotB;
                bs.Version++;
            }
        }

        public static IntPtr HkHingeConstraintData_Create() { return RegisterConstraintData(new HingeData()).At; }

        public static void HkHingeConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB, Vector3 axisA, Vector3 axisB)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is HingeData h)
            {
                h.PivotA = pivotA;
                h.PivotB = pivotB;
                h.AxisA = axisA;
                h.AxisB = axisB;
                h.Version++;
            }
        }

        public static void HkHingeConstraintData_SetInWorldSpace(IntPtr instance, Matrix bodyATransform, Matrix bodyBTransform, Vector3 pivot, Vector3 axis)
        {
            Matrix invA = Matrix.Invert(bodyATransform);
            Matrix invB = Matrix.Invert(bodyBTransform);
            HkHingeConstraintData_SetInBodySpaceInternal(instance,
                Vector3.Transform(pivot, invA), Vector3.Transform(pivot, invB),
                Vector3.TransformNormal(axis, invA), Vector3.TransformNormal(axis, invB));
        }

        // ---- HkVelocityConstraintMotor & HkLimitedForceConstraintMotor

        public static IntPtr HkVelocityConstraintMotor_Create(float velocityTarget, float maxForce)
        {
            var motor = new MotorData { At = Memory.New(), VelocityTarget = velocityTarget, MaxForce = maxForce, MinForce = -maxForce };
            Motors[motor.At] = motor;
            return motor.At;
        }

        public static float HkVelocityConstraintMotor_GetTau(IntPtr instance) { MotorData m; return Motors.TryGetValue(instance, out m) ? m.Tau : 1f; }
        public static void HkVelocityConstraintMotor_SetTau(IntPtr instance, float value) { MotorData m; if (Motors.TryGetValue(instance, out m)) { m.Tau = value; m.Version++; } }
        public static float HkVelocityConstraintMotor_GetVelocityTarget(IntPtr instance) { MotorData m; return Motors.TryGetValue(instance, out m) ? m.VelocityTarget : 0f; }

        public static void HkVelocityConstraintMotor_SetVelocityTarget(IntPtr instance, float value)
        {
            MotorData m;
            if (Motors.TryGetValue(instance, out m) && m.VelocityTarget != value)
            {
                m.VelocityTarget = value;
                m.Version++;
            }
        }

        public static bool HkVelocityConstraintMotor_GetConstantRecoveryVelocity(IntPtr instance) { MotorData m; return Motors.TryGetValue(instance, out m) && m.ConstantRecoveryVelocity; }
        public static void HkVelocityConstraintMotor_SetConstantRecoveryVelocity(IntPtr instance, bool value) { MotorData m; if (Motors.TryGetValue(instance, out m)) m.ConstantRecoveryVelocity = value; }

        public static float HkLimitedForceConstraintMotor_GetMinForce(IntPtr instance) { MotorData m; return Motors.TryGetValue(instance, out m) ? m.MinForce : 0f; }

        public static void HkLimitedForceConstraintMotor_SetMinForce(IntPtr instance, float value)
        {
            MotorData m;
            if (Motors.TryGetValue(instance, out m) && m.MinForce != value)
            {
                m.MinForce = value;
                m.Version++;
            }
        }

        public static float HkLimitedForceConstraintMotor_GetMaxForce(IntPtr instance) { MotorData m; return Motors.TryGetValue(instance, out m) ? m.MaxForce : 0f; }

        public static void HkLimitedForceConstraintMotor_SetMaxForce(IntPtr instance, float value)
        {
            MotorData m;
            if (Motors.TryGetValue(instance, out m) && m.MaxForce != value)
            {
                m.MaxForce = value;
                m.Version++;
            }
        }

        // ---- HkLimitedHingeConstraintData

        public static IntPtr HkLimitedHingeConstraintData_Create() { return RegisterConstraintData(new LimitedHingeData()).At; }

        public static void HkLimitedHingeConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB, Vector3 axisA, Vector3 axisB, Vector3 axisAPerp, Vector3 axisBPerp)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is LimitedHingeData lh)
            {
                lh.PivotA = pivotA;
                lh.PivotB = pivotB;
                lh.AxisA = axisA;
                lh.AxisB = axisB;
                lh.AxisAPerp = axisAPerp;
                lh.AxisBPerp = axisBPerp;
                lh.Version++;
            }
        }

        public static void HkLimitedHingeConstraintData_SetInWorldSpace(IntPtr instance, Matrix bodyATransform, Matrix bodyBTransform, Vector3 pivot, Vector3 axis)
        {
            Matrix invA = Matrix.Invert(bodyATransform);
            Matrix invB = Matrix.Invert(bodyBTransform);
            Vector3 perp = Math.Abs(axis.X) < 0.9f ? Vector3.Cross(axis, Vector3.UnitX) : Vector3.Cross(axis, Vector3.UnitY);
            perp.Normalize();
            HkLimitedHingeConstraintData_SetInBodySpaceInternal(instance,
                Vector3.Transform(pivot, invA), Vector3.Transform(pivot, invB),
                Vector3.TransformNormal(axis, invA), Vector3.TransformNormal(axis, invB),
                Vector3.TransformNormal(perp, invA), Vector3.TransformNormal(perp, invB));
        }

        public static void HkLimitedHingeConstraintData_SetMotor(IntPtr instance, IntPtr motor)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is LimitedHingeData lh)
            {
                lh.Motor = motor;
                lh.Version++;
            }
        }

        public static bool HkLimitedHingeConstraintData_IsMotorEnabled(IntPtr instance)
        {
            ConstraintDataBase data;
            return ConstraintDatas.TryGetValue(instance, out data) && data is LimitedHingeData lh && lh.MotorEnabled;
        }

        public static void HkLimitedHingeConstraintData_SetMotorEnabled(IntPtr instance, IntPtr constraint, bool enabled)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is LimitedHingeData lh && lh.MotorEnabled != enabled)
            {
                lh.MotorEnabled = enabled;
                lh.Version++;
            }
        }

        public static float HkLimitedHingeConstraintData_GetTargetAngle(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.TargetAngle : 0f; }
        public static void HkLimitedHingeConstraintData_SetTargetAngle(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh) { lh.TargetAngle = value; lh.Version++; } }
        public static float HkLimitedHingeConstraintData_GetMaxFrictionTorque(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.MaxFrictionTorque : 0f; }

        public static void HkLimitedHingeConstraintData_SetMaxFrictionTorque(IntPtr instance, float value)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh && lh.MaxFrictionTorque != value)
            {
                lh.MaxFrictionTorque = value;
                lh.Version++;
            }
        }

        public static float HkLimitedHingeConstraintData_GetMinAngularLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.MinLimit : float.NegativeInfinity; }

        public static void HkLimitedHingeConstraintData_SetMinAngularLimit(IntPtr instance, float value)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh)
            {
                lh.MinLimit = value;
                lh.LimitsEnabled = !float.IsInfinity(lh.MinLimit) && !float.IsInfinity(lh.MaxLimit);
                lh.Version++;
            }
        }

        public static float HkLimitedHingeConstraintData_GetMaxAngularLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.MaxLimit : float.PositiveInfinity; }

        public static void HkLimitedHingeConstraintData_SetMaxAngularLimit(IntPtr instance, float value)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh)
            {
                lh.MaxLimit = value;
                lh.LimitsEnabled = !float.IsInfinity(lh.MinLimit) && !float.IsInfinity(lh.MaxLimit);
                lh.Version++;
            }
        }

        public static void HkLimitedHingeConstraintData_DisableLimits(IntPtr instance)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh && lh.LimitsEnabled)
            {
                lh.LimitsEnabled = false;
                lh.MinLimit = float.NegativeInfinity;
                lh.MaxLimit = float.PositiveInfinity;
                lh.Version++;
            }
        }

        public static bool HkLimitedHingeConstraintData_SetInertiaStabilizationFactor(IntPtr instance, float value) { HkConstraintData_SetInertiaStabilizationFactor(instance, value); return true; }
        public static bool HkLimitedHingeConstraintData_GetInertiaStabilizationFactor(IntPtr instance, out float outResult) { outResult = HkConstraintData_GetInertiaStabilizationFactor(instance); return true; }
        public static Vector3 HkLimitedHingeConstraintData_GetBodyAPos(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.PivotA : Vector3.Zero; }
        public static Vector3 HkLimitedHingeConstraintData_GetBodyBPos(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is LimitedHingeData lh ? lh.PivotB : Vector3.Zero; }
        public static byte HkLimitedHingeConstraintData_GetIsInitialized(IntPtr constraint) { ConstraintRecord r; return Constraints.TryGetValue(constraint, out r) ? r.IsInitialized : (byte)0; }
        public static void HkLimitedHingeConstraintData_SetIsInitialized(IntPtr constraint, byte value) { ConstraintRecord r; if (Constraints.TryGetValue(constraint, out r)) r.IsInitialized = value; }
        public static float HkLimitedHingeConstraintData_GetPreviousTargetAngle(IntPtr constraint) { ConstraintRecord r; return Constraints.TryGetValue(constraint, out r) ? r.PreviousTargetAngle : 0f; }
        public static void HkLimitedHingeConstraintData_SetPreviousTargetAngle(IntPtr constraint, float value) { ConstraintRecord r; if (Constraints.TryGetValue(constraint, out r)) r.PreviousTargetAngle = value; }
        public static float HkLimitedHingeConstraintData_GetCurrentAngle(IntPtr constraint) { ConstraintRecord r; return Constraints.TryGetValue(constraint, out r) ? r.CurrentAngle : 0f; }

        public static void HkLimitedHingeConstraintData_SetCurrentAngle(IntPtr constraint, float value)
        {
            ConstraintRecord r;
            if (Constraints.TryGetValue(constraint, out r))
            {
                r.CurrentAngle = value;
                r.HasAngleSample = true;
            }
        }

        // ---- HkPrismaticConstraintData

        public static IntPtr HkPrismaticConstraintData_Create() { return RegisterConstraintData(new PrismaticData()).At; }

        public static void HkPrismaticConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB, Vector3 axisA, Vector3 axisB, Vector3 axisAPerp, Vector3 axisBPerp)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is PrismaticData p)
            {
                p.PivotA = pivotA;
                p.PivotB = pivotB;
                p.AxisA = axisA;
                p.AxisB = axisB;
                p.AxisAPerp = axisAPerp;
                p.AxisBPerp = axisBPerp;
                p.Version++;
            }
        }

        public static void HkPrismaticConstraintData_SetInWorldSpace(IntPtr instance, Matrix bodyATransform, Matrix bodyBTransform, Vector3 pivot, Vector3 axis)
        {
            Matrix invA = Matrix.Invert(bodyATransform);
            Matrix invB = Matrix.Invert(bodyBTransform);
            Vector3 perp = Math.Abs(axis.X) < 0.9f ? Vector3.Cross(axis, Vector3.UnitX) : Vector3.Cross(axis, Vector3.UnitY);
            perp.Normalize();
            HkPrismaticConstraintData_SetInBodySpaceInternal(instance,
                Vector3.Transform(pivot, invA), Vector3.Transform(pivot, invB),
                Vector3.TransformNormal(axis, invA), Vector3.TransformNormal(axis, invB),
                Vector3.TransformNormal(perp, invA), Vector3.TransformNormal(perp, invB));
        }

        public static float HkPrismaticConstraintData_GetMaximumLinearLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p ? p.MaxLimit : float.PositiveInfinity; }
        public static void HkPrismaticConstraintData_SetMaximumLinearLimit(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.MaxLimit = value; p.Version++; } }
        public static float HkPrismaticConstraintData_GetMinimumLinearLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p ? p.MinLimit : float.NegativeInfinity; }
        public static void HkPrismaticConstraintData_SetMinimumLinearLimit(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.MinLimit = value; p.Version++; } }
        public static float HkPrismaticConstraintData_GetMaxFrictionForce(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p ? p.MaxFrictionForce : 0f; }
        public static void HkPrismaticConstraintData_SetMaxFrictionForce(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.MaxFrictionForce = value; p.Version++; } }
        public static float HkPrismaticConstraintData_GetTargetPosition(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p ? p.TargetPosition : 0f; }
        public static void HkPrismaticConstraintData_SetTargetPosition(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.TargetPosition = value; p.Version++; } }
        public static void HkPrismaticConstraintData_SetMotor(IntPtr instance, IntPtr motor) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.Motor = motor; p.Version++; } }
        public static bool HkPrismaticConstraintData_IsMotorEnabled(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p && p.MotorEnabled; }
        public static void HkPrismaticConstraintData_SetMotorEnabled(IntPtr instance, IntPtr constraint, bool enabled) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is PrismaticData p) { p.MotorEnabled = enabled; p.Version++; } }

        // ---- HkCustomWheelConstraintData & HkWheelConstraintData

        public static IntPtr HkCustomWheelConstraintData_Create() { return RegisterConstraintData(new WheelData()).At; }
        public static IntPtr HkWheelConstraintData_Create() { return RegisterConstraintData(new WheelData()).At; }

        public static void HkCustomWheelConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB, Vector3 axleA, Vector3 axleB, Vector3 suspensionAxisB, Vector3 steeringAxisB)
        {
            ConstraintDataBase data;
            if (ConstraintDatas.TryGetValue(instance, out data) && data is WheelData w)
            {
                w.PivotA = pivotA;
                w.PivotB = pivotB;
                w.AxleA = axleA;
                w.AxleB = axleB;
                w.SuspensionAxisB = suspensionAxisB;
                w.SteeringAxisB = steeringAxisB;
                w.Version++;
            }
        }

        public static void HkWheelConstraintData_SetInBodySpaceInternal(IntPtr instance, Vector3 pivotA, Vector3 pivotB, Vector3 axleA, Vector3 axleB, Vector3 suspensionAxisB, Vector3 steeringAxisB)
        {
            HkCustomWheelConstraintData_SetInBodySpaceInternal(instance, pivotA, pivotB, axleA, axleB, suspensionAxisB, steeringAxisB);
        }

        public static void HkWheelConstraintData_SetInWorldSpace(IntPtr instance, Matrix wheelBody, Matrix chassisBody, Vector3 pivot, Vector3 axle, Vector3 suspensionAxis, Vector3 steeringAxis)
        {
            Matrix invA = Matrix.Invert(wheelBody);
            Matrix invB = Matrix.Invert(chassisBody);
            HkCustomWheelConstraintData_SetInBodySpaceInternal(instance,
                Vector3.Transform(pivot, invA), Vector3.Transform(pivot, invB),
                Vector3.TransformNormal(axle, invA), Vector3.TransformNormal(axle, invB),
                Vector3.TransformNormal(suspensionAxis, invB), Vector3.TransformNormal(steeringAxis, invB));
        }

        public static bool HkCustomWheelConstraintData_GetLimitsEnabled(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.LimitsEnabled; }
        public static void HkCustomWheelConstraintData_SetLimitsEnabled(IntPtr instance, bool value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.LimitsEnabled != value) { w.LimitsEnabled = value; w.Version++; } }
        public static float HkCustomWheelConstraintData_GetSuspensionMinLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w ? w.SuspensionMinLimit : 0f; }
        public static void HkCustomWheelConstraintData_SetSuspensionMinLimit(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.SuspensionMinLimit != value) { w.SuspensionMinLimit = value; w.Version++; } }
        public static float HkCustomWheelConstraintData_GetSuspensionMaxLimit(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w ? w.SuspensionMaxLimit : 0f; }
        public static void HkCustomWheelConstraintData_SetSuspensionMaxLimit(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.SuspensionMaxLimit != value) { w.SuspensionMaxLimit = value; w.Version++; } }
        public static void HkWheelConstraintData_SetSuspensionMinLimit(IntPtr instance, float value) { HkCustomWheelConstraintData_SetSuspensionMinLimit(instance, value); }
        public static void HkWheelConstraintData_SetSuspensionMaxLimit(IntPtr instance, float value) { HkCustomWheelConstraintData_SetSuspensionMaxLimit(instance, value); }
        public static bool HkCustomWheelConstraintData_GetFrictionEnabled(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.FrictionEnabled; }
        public static void HkCustomWheelConstraintData_SetFrictionEnabled(IntPtr instance, bool value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.FrictionEnabled != value) { w.FrictionEnabled = value; w.Version++; } }
        public static float HkCustomWheelConstraintData_GetMaxFrictionTorque(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w ? w.MaxFrictionTorque : 0f; }
        public static void HkCustomWheelConstraintData_SetMaxFrictionTorque(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.MaxFrictionTorque != value) { w.MaxFrictionTorque = value; w.Version++; } }
        public static void HkCustomWheelConstraintData_SetSuspensionStrength(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.SuspensionStrength != value) { w.SuspensionStrength = value; w.Version++; } }
        public static void HkWheelConstraintData_SetSuspensionStrength(IntPtr instance, float value) { HkCustomWheelConstraintData_SetSuspensionStrength(instance, value); }
        public static void HkCustomWheelConstraintData_SetSuspensionDamping(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.SuspensionDamping != value) { w.SuspensionDamping = value; w.Version++; } }
        public static void HkWheelConstraintData_SetSuspensionDamping(IntPtr instance, float value) { HkCustomWheelConstraintData_SetSuspensionDamping(instance, value); }
        public static void HkCustomWheelConstraintData_SetSteeringAngle(IntPtr instance, float value) { ConstraintDataBase d; if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.SteeringAngle != value) { w.SteeringAngle = value; w.Version++; } }
        public static void HkWheelConstraintData_SetSteeringAngle(IntPtr instance, float value) { HkCustomWheelConstraintData_SetSteeringAngle(instance, value); }

        public static void HkCustomWheelConstraintData_SetAngleLimits(IntPtr instance, float min, float max)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w)
            {
                w.AngleMin = min;
                w.AngleMax = max;
                w.LimitsEnabled = true;
                w.Version++;
            }
        }

        public static float HkCustomWheelConstraintData_GetAngleLimitsMin(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w ? w.AngleMin : float.NegativeInfinity; }
        public static float HkCustomWheelConstraintData_GetAngleLimitsMax(IntPtr instance) { ConstraintDataBase d; return ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w ? w.AngleMax : float.PositiveInfinity; }

        public static void HkCustomWheelConstraintData_DisableLimits(IntPtr instance)
        {
            ConstraintDataBase d;
            if (ConstraintDatas.TryGetValue(instance, out d) && d is WheelData w && w.LimitsEnabled)
            {
                w.LimitsEnabled = false;
                w.Version++;
            }
        }

        public static float HkCustomWheelConstraintData_GetCurrentAngle(IntPtr constraint) { ConstraintRecord r; return Constraints.TryGetValue(constraint, out r) ? r.CurrentAngle : 0f; }

        public static void HkCustomWheelConstraintData_SetCurrentAngle(IntPtr constraint, float angle)
        {
            ConstraintRecord r;
            if (Constraints.TryGetValue(constraint, out r))
            {
                r.CurrentAngle = angle;
                r.HasAngleSample = true;
            }
        }
    }
}
