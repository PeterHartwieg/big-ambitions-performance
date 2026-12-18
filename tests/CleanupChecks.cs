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
        check(p.Due(70,baseMem+1024,false,false,false)==CleanupReason.None && p.SkippedFlatHeap==1 && p.DeadlineAt==130,"flat heap defers deadline instead of stalling for kilobytes");
        check(p.Due(130,effectiveMem,false,false,false)==CleanupReason.Deadline,"real memory growth (>=64 MiB) runs cleanup at deadline");
        check(p.Due(20,baseMem+1024,true,false,false)==CleanupReason.None,"flat heap skips hidden opportunity too");
        check(p.Due(20,effectiveMem,true,false,false)==CleanupReason.Hidden,"opaque screen with >=64 MiB growth is an early opportunity");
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
        check(batch.Due(1809.999,effectiveMem,false,false,false)==CleanupReason.None &&
            batch.Due(1810,effectiveMem,false,false,false)==CleanupReason.Deadline,"thirty-minute batch still fires at deadline when heap grew >=64 MiB");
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
        check(batch.Due(1001,effectiveMem,true,false,false)==CleanupReason.Hidden,"hidden opportunity with real growth runs before deadline");
        batch.ResetSession();
        foreach(long memory in new long[]{0,-1})
        {
            try{batch.Request(1000,memory);check(false,"missing memory baseline rejected");}
            catch(ArgumentOutOfRangeException){check(!batch.Pending,"failed telemetry cannot create an unbounded request");}
        }
        // Flat-heap 4-day soak (simulating run2-on's +120 MB / +33 KB..6.5 MB/day profile): 0 mid-play sweeps!
        batch.SetDelaySeconds(300);
        batch.ObserveBaseline(3800L * 1024 * 1024);
        int flatSweeps = 0;
        for (int t = 0; t <= 3600; t += 10)
        {
            if (t % 900 == 0) batch.Request(t, 3800L * 1024 * 1024 + t * 4096L); // +14 MiB total over 1h
            if (batch.Due(t, 3800L * 1024 * 1024 + t * 4096L, t % 1800 == 0, false, false) != CleanupReason.None)
            { flatSweeps++; batch.Clear(); }
        }
        check(flatSweeps == 0 && batch.Pending && batch.RequestsInBatch == 5 && batch.SkippedFlatHeap > 0,
            "flat-heap 4-day session coalesces all midnights with zero mid-play sweeps");
        // Growing-heap scenario (+70 MiB per day): sweeps fire at deadline as expected!
        batch.ResetSession();
        batch.SetDelaySeconds(300);
        batch.ObserveBaseline(baseMem);
        int growthSweeps = 0;
        for (int day = 0; day < 4; day++)
        {
            double tReq = day * 900;
            long mem = baseMem + (day + 1) * (70L * 1024 * 1024);
            batch.Request(tReq, mem);
            if (batch.Due(tReq + 300, mem, false, false, false) == CleanupReason.Deadline)
            {
                growthSweeps++;
                batch.Clear();
                batch.ObserveBaseline(mem);
            }
        }
        check(growthSweeps == 4 && !batch.Pending, "growing heap (+70 MiB/day) sweeps on every deadline");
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
