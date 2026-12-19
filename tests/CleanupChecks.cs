using System;
using System.Linq;
using CityPerformance;
static class CleanupChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var p=new CleanupPlan();
        p.SetDelaySeconds(60); // Preserve the one-minute mode as a selectable minimum.
        long baseMem = 100L * 1024 * 1024;
        long effectiveMem = baseMem + CleanupPlan.MinimumEffectiveGrowthBytes;
        check(p.Due(0,0,true,true,false)==CleanupReason.None,"no invented cleanup before a request");
        check(p.Request(10,baseMem),"first midnight queues cleanup");
        check(!p.Request(69,baseMem+1024) && p.RequestedAt==10 && p.MemoryAtRequest==baseMem,"later midnight coalesces without postponing deadline or memory baseline");
        check(p.Due(69.999,effectiveMem,false,false,false)==CleanupReason.None,"visible play waits below the bound even with growth");
        check(p.Due(70,baseMem+1024,false,false,false)==CleanupReason.Deadline,"hard ceiling fires at deadline even on a flat heap");
        check(p.Due(20,baseMem+1024,true,false,false)==CleanupReason.None && p.SkippedFlatHidden==1,"flat heap skips hidden opportunity in the first half of the window");
        check(p.Due(20,effectiveMem,true,false,false)==CleanupReason.Hidden,"opaque screen with >=64 MiB growth runs immediately in the first half");
        check(p.Due(40,baseMem+1024,true,false,false)==CleanupReason.Hidden,"second half of window drains flat heap on hidden screen before active-play ceiling");
        check(p.Due(20,baseMem,false,true,false)==CleanupReason.MemoryPressure,"low-memory signal ends deferral regardless of heap delta");
        check(p.Due(20,baseMem+CleanupPlan.GrowthLimitBytes,false,false,false)==CleanupReason.MemoryPressure,"256 MiB growth immediately triggers MemoryPressure");
        check(p.Due(20,baseMem-1,false,false,false)==CleanupReason.None,"falling memory does not wrap into pressure");
        check(p.Due(140,effectiveMem,true,true,true)==CleanupReason.None,"active save or earlier cleanup takes precedence");
        check(p.Due(140,effectiveMem,false,false,false)==CleanupReason.Deadline,"overdue cleanup executes when blocker clears");
        check(p.Due(9,baseMem,false,false,false)==CleanupReason.Deadline,"clock reset cannot strand cleanup");
        p.Clear();p.Clear();check(!p.Pending,"drain and repeated teardown remove pending state");
        check(p.Request(100,baseMem*2),"next request can start cleanly");
        p.ResetSession();
        try{p.Request(double.NaN,0);check(false,"NaN request rejected");}catch(ArgumentOutOfRangeException){check(!p.Pending,"invalid request cannot strand a pending cleanup");}

        var batch=new CleanupPlan();
        check(batch.DelaySeconds==1800,"memory-aware cleanup defaults to thirty minutes");
        batch.ObserveBaseline(baseMem);
        batch.Request(10,baseMem + 1024);
        batch.Request(210,baseMem + 2048);
        check(batch.RequestsInBatch==2 && batch.RequestedAt==10 && batch.MemoryAtRequest==baseMem+1024 && batch.DeadlineAt==1810,
            "two midnights share the oldest request, deadline and memory baseline");
        check(batch.Due(70,effectiveMem,false,false,false)==CleanupReason.None,"old one-minute deadline no longer forces a sweep");
        check(batch.Due(909.999,baseMem+1024,true,false,false)==CleanupReason.None,"flat heap still skips hidden before half-window (15 min)");
        check(batch.Due(910,baseMem+1024,true,false,false)==CleanupReason.Hidden,"flat heap drains silently on hidden screen once half-window (15 min) is reached");
        check(batch.Due(1809.999,baseMem+1024,false,false,false)==CleanupReason.None &&
            batch.Due(1810,baseMem+1024,false,false,false)==CleanupReason.Deadline,"thirty-minute hard ceiling fires on flat heap if no hidden screen occurred");
        batch.SetDelaySeconds(3600);
        check(batch.DeadlineAt==1810,"increasing the slider cannot extend pending work");
        batch.SetDelaySeconds(60);
        check(batch.DeadlineAt==70 && batch.Due(210,effectiveMem,false,false,false)==CleanupReason.Deadline,
            "reducing the slider shortens the pending deadline");
        check(batch.Due(500,effectiveMem,true,true,true)==CleanupReason.None,"save blocker also takes precedence over a shortened deadline");
        batch.Clear();
        check(batch.RequestsInBatch==0 && batch.DeadlineAt==0 && batch.DelaySeconds==60,"draining forgets the batch but keeps configuration");
        batch.SetDelaySeconds(-100);check(batch.DelaySeconds==60,"negative preference clamps to one minute");
        batch.SetDelaySeconds(double.MaxValue);check(batch.DelaySeconds==3600,"oversized preference clamps to sixty minutes");
        batch.SetDelaySeconds(double.NaN);check(batch.DelaySeconds==1800,"invalid numeric preference uses bounded default");
        batch.SetDelaySeconds(double.PositiveInfinity);check(batch.DelaySeconds==1800,"infinite preference cannot remove deadline");
        batch.Request(1000,baseMem);
        check(batch.Due(1001,0,false,false,false)==CleanupReason.MemoryUnavailable &&
            batch.Due(1001,-1,false,false,false)==CleanupReason.MemoryUnavailable,"missing memory telemetry ends batching");
        check(batch.Due(1001,0,true,true,true)==CleanupReason.None,"missing telemetry does not overlap an active save");
        check(batch.Due(1001,baseMem+CleanupPlan.GrowthLimitBytes-1,false,false,false)==CleanupReason.None &&
            batch.Due(1001,baseMem+CleanupPlan.GrowthLimitBytes,false,false,false)==CleanupReason.MemoryPressure,
            "larger batching window retains the 256 MiB growth guard");
        check(batch.Due(1001,effectiveMem,true,false,false)==CleanupReason.Hidden,"hidden opportunity with real growth runs before half-window");
        batch.ResetSession();
        foreach(long memory in new long[]{0,-1})
        {
            try{batch.Request(1000,memory);check(false,"missing memory baseline rejected");}
            catch(ArgumentOutOfRangeException){check(!batch.Pending,"failed telemetry cannot create an unbounded request");}
        }
        // Low-water mark check: a high StartCity reading followed by a GC dip must lower BaselineMemory so real growth is not masked.
        batch.ResetSession();
        batch.SetDelaySeconds(1800);
        long highLoadMem = 4000L * 1024 * 1024;
        long dippedMem = 3700L * 1024 * 1024;
        batch.ObserveBaseline(highLoadMem);
        batch.Request(100, highLoadMem);
        check(batch.Due(120, dippedMem, false, false, false) == CleanupReason.None && batch.BaselineMemory == dippedMem,
            "post-load memory drop lowers the low-water baseline");
        check(batch.Due(130, dippedMem + CleanupPlan.MinimumEffectiveGrowthBytes, true, false, false) == CleanupReason.Hidden,
            "64 MiB growth above the post-dip low-water mark triggers early hidden sweep despite staying below initial load peak");
        check(batch.Due(140, dippedMem + CleanupPlan.GrowthLimitBytes, false, false, false) == CleanupReason.MemoryPressure,
            "256 MiB growth above the post-dip low-water mark triggers immediate pressure despite staying below initial load peak");
        // Post-sweep baseline reset: legitimate city growth after a sweep resets the baseline so steady play does not loop in pressure.
        batch.Clear();
        long postSweepMem = dippedMem + (200L * 1024 * 1024);
        batch.ObserveBaseline(postSweepMem);
        batch.Request(200, postSweepMem);
        check(batch.Due(260, postSweepMem + (60L * 1024 * 1024), true, false, false) == CleanupReason.None &&
            batch.Due(260, postSweepMem + CleanupPlan.MinimumEffectiveGrowthBytes, true, false, false) == CleanupReason.Hidden,
            "completed sweep resets low-water baseline to post-sweep memory for subsequent growth checks");
        // Overlapping request queued during an in-flight sweep must adopt the post-sweep baseline without extending its deadline.
        batch.ResetSession();
        batch.SetDelaySeconds(1800);
        batch.Request(300, dippedMem);
        batch.ObserveBaseline(highLoadMem);
        check(batch.RequestedAt == 300 && batch.DeadlineAt == 2100 && batch.MemoryAtRequest == highLoadMem &&
            batch.Due(310, highLoadMem, false, false, false) == CleanupReason.None &&
            batch.Due(320, highLoadMem + CleanupPlan.GrowthLimitBytes, false, false, false) == CleanupReason.MemoryPressure,
            "overlapping request resets memory baseline on post-sweep observation while keeping its original deadline");
        batch.Clear();
        batch.Request(2200,baseMem);
        check(batch.Due(2199,baseMem,false,false,false)==CleanupReason.Deadline,"clock rollback still cannot strand a batched request");

        var d=new DetailStore(4,3,3);
        d.Add(new DetailSample{Method=0,Frame=10,Day=2,Hour=0,Ms=277,DayBoundary=1},false);
        d.Add(new DetailSample{Method=1,Frame=10,Day=2,Hour=0,Ms=.01,DayBoundary=1},false);
        for(int i=0;i<250000;i++)d.Add(new DetailSample{Method=2,Frame=i+11,Ms=.001},false);
        check(d.Count==2 && d.DailyCount==2 && d.Counter(2).Calls==250000,"frequent shared callbacks cannot erase midnight samples; all still counted");
        for(int i=0;i<100;i++)d.Add(new DetailSample{Method=2,Frame=i+300000,Ms=2},false);
        var snapshot=d.Snapshot();
        check(snapshot.Length==6 && snapshot[0].Method==0 && snapshot[1].Method==1,"normal slow-call overflow cannot evict daily context");
        check(d.Overwritten==96 && d.DailyOverwritten==0,"independent overwrite counts");
        d.Add(new DetailSample{Method=1,Frame=400000,Ms=.01,Failed=1,DayBoundary=1},false);
        d.Add(new DetailSample{Method=0,Frame=400001,Ms=60,DayBoundary=1},false);
        check(d.DailyCount==3 && d.DailyOverwritten==1 && d.Counter(1).Errors==1,"daily capacity is bounded and preserves failure accounting");
        check(snapshot[0].Ms==277,"export snapshot survives subsequent daily overwrite");
        check(d.Snapshot().Count(x=>x.DayBoundary!=0)==3,"export carries explicit day-boundary context");
        d.Clear();check(d.Count==0 && d.DailyCount==0 && d.DailyOverwritten==0 && d.Counter(2).Calls==0,"new city clears both rings and counters");
    }
}
