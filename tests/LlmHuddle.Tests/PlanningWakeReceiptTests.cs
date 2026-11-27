using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Tests;

public sealed class PlanningWakeReceiptTests
{
    private static string Id()=>Guid.NewGuid().ToString("N");
    [Fact]
    public void DurableReceiptIsPrincipalRevisionAndLeaseFencedAndRetainedAfterStop()
    {
        var root=Directory.CreateTempSubdirectory("planning-receipt-").FullName;
        try
        {
            var path=Path.Combine(root,"planning.db");var store=new PlanningHuddleStore(path);
            var plan=store.Create("news","Plan",["carbon","claude"],Id());var request=Id();
            Assert.Throws<UnauthorizedAccessException>(()=>store.ClaimWake("outsider",plan.HuddleId,1,request,"antigravity"));
            Assert.Throws<InvalidOperationException>(()=>store.ClaimWake("carbon",plan.HuddleId,2,request,"antigravity"));
            var claim=store.ClaimWake("carbon",plan.HuddleId,1,request,"antigravity");Assert.True(claim.Acquired);
            var duplicate=new PlanningHuddleStore(path).ClaimWake("carbon",plan.HuddleId,1,request,"antigravity");
            Assert.False(duplicate.Acquired);Assert.Empty(duplicate.Lease);
            Assert.Throws<ArgumentException>(()=>store.CompleteWake("carbon",plan.HuddleId,1,request,"antigravity",duplicate.Lease,"failed"));
            Assert.Throws<UnauthorizedAccessException>(()=>store.CompleteWake("claude",plan.HuddleId,1,request,"antigravity",claim.Lease,"accepted"));
            Assert.Throws<UnauthorizedAccessException>(()=>store.CompleteWake("carbon",plan.HuddleId,1,request,"antigravity",Id(),"accepted"));
            var accepted=store.CompleteWake("carbon",plan.HuddleId,1,request,"antigravity",claim.Lease,"accepted");
            Assert.Equal(accepted,store.CompleteWake("carbon",plan.HuddleId,1,request,"antigravity",claim.Lease,"accepted"));
            Assert.Throws<InvalidOperationException>(()=>store.CompleteWake("carbon",plan.HuddleId,1,request,"antigravity",claim.Lease,"failed"));
            store.Stop("news",plan.HuddleId,1,Id());
            Assert.Equal(accepted,Assert.Single(new PlanningHuddleStore(path).WakeReceipts("news",plan.HuddleId)));
            Assert.DoesNotContain(store.Read("carbon",plan.HuddleId).Events,e=>e.Kind=="planning.discussion");
            Assert.Throws<KeyNotFoundException>(()=>store.WakeReceipts("influence",plan.HuddleId));
            Assert.Throws<InvalidOperationException>(()=>store.ClaimWake("carbon",plan.HuddleId,1,Id(),"text"));
            var another=store.Create("news","Another plan",["carbon","claude"],Id());
            var inFlight=store.ClaimWake("carbon",another.HuddleId,1,Id(),"text");
            store.Stop("news",another.HuddleId,1,Id());
            var observed=store.CompleteWake("carbon",another.HuddleId,1,inFlight.Receipt.RequestId,"text",inFlight.Lease,"uncertain");
            Assert.Equal("uncertain",observed.Status);
            Assert.False(store.Read("carbon",another.HuddleId).Huddle.WorkAuthorized);
        }
        finally{Directory.Delete(root,true);}
    }
}
