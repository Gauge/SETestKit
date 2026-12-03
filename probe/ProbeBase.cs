using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace SETestKit.Probe
{
	/// <summary>
	/// A scripted in-game test (SETestKit, "setk live e2e"). setk deploys this file beside the probe's
	/// own scripts: into the mod's script folder (setk.ini [probe] mode=inject, so the probe can use
	/// the mod's internal members) or as a mod of its own (mode=mod). C# 6, whitelisted API only.
	///
	/// Subclass it, give the subclass [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)],
	/// name the log tag setk.ini expects, and schedule steps by simulation tick (60 a second):
	///
	///   protected override string Tag { get { return "MyProbe"; } }
	///   protected override void Schedule()
	///   {
	///       At(120, () => Check(MyThing.Loaded, "the session component loaded"));
	///       At(300, CheckAfterSpawn);
	///   }
	///
	/// Every check logs one line, which setk reads back from the game log:
	///   [Tag] PASS what held            [Tag] FAIL what did not
	///   [Tag] DEFECT R## a known defect reproduced (does not fail the run)
	///   [Tag] INFO anything             [Tag] READY name (a moment worth a screenshot)
	///   [Tag] DONE pass=N fail=N defect=N
	/// A step that throws is a FAIL. After the last step the probe logs DONE by itself.
	/// </summary>
	public abstract class ProbeBase : MySessionComponentBase
	{
		/// <summary>The log tag; must match setk.ini [probe] tag.</summary>
		protected abstract string Tag { get; }

		/// <summary>Called once, on the first update, to register steps with <see cref="At"/>.</summary>
		protected abstract void Schedule();

		/// <summary>Run only where the session is the server (the default), or on every machine.</summary>
		protected virtual bool ServerOnly { get { return true; } }

		/// <summary>Simulation ticks since the probe started.</summary>
		protected int Tick { get; private set; }

		protected int Passed { get { return pass; } }
		protected int Failed { get { return fail; } }

		readonly SortedDictionary<int, List<Action>> steps = new SortedDictionary<int, List<Action>>();
		int pass, fail, defect, lastStep;
		bool scheduled, done, stopped;

		/// <summary>Runs step at the given tick (several may share a tick; they run in order).</summary>
		protected void At(int tick, Action step)
		{
			List<Action> list;
			if (!steps.TryGetValue(tick, out list))
				steps[tick] = list = new List<Action>();
			list.Add(step);
			if (tick > lastStep)
				lastStep = tick;
		}

		protected void Log(string line) { MyLog.Default.Info("[" + Tag + "] " + line); }
		protected void Pass(string what) { pass++; Log("PASS " + what); }
		protected void Fail(string what) { fail++; Log("FAIL " + what); }
		protected void Info(string what) { Log("INFO " + what); }
		protected void Defect(string id, string what) { defect++; Log("DEFECT " + id + " " + what); }
		protected void Ready(string name) { Log("READY " + name); }

		protected bool Check(bool ok, string what)
		{
			if (ok) Pass(what); else Fail(what);
			return ok;
		}

		/// <summary>A check later steps depend on: when it fails, the remaining steps are skipped and the probe finishes.</summary>
		protected bool Require(bool ok, string what)
		{
			if (!Check(ok, what))
			{
				Log("INFO stopping: later steps need this");
				stopped = true;
			}
			return ok;
		}

		/// <summary>Finishes now (otherwise automatic after the last step).</summary>
		protected void Done()
		{
			if (done)
				return;
			done = true;
			Log("DONE pass=" + pass + " fail=" + fail + " defect=" + defect);
		}

		public override void UpdateAfterSimulation()
		{
			if (done || MyAPIGateway.Session == null)
				return;
			if (ServerOnly && !MyAPIGateway.Session.IsServer)
				return;

			if (!scheduled)
			{
				scheduled = true;
				Log("START");
				try { Schedule(); }
				catch (Exception e) { Fail("Schedule threw: " + e); Done(); return; }
			}

			Tick++;
			List<Action> now;
			if (!stopped && steps.TryGetValue(Tick, out now))
			{
				foreach (Action step in now)
				{
					try { step(); }
					catch (Exception e) { Fail("step at tick " + Tick + " threw: " + e); }
					if (stopped || done)
						break;
				}
			}

			if (stopped || Tick >= lastStep)
				Done();
		}
	}
}
