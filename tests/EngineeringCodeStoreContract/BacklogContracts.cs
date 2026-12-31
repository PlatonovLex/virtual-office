using VirtualOffice.Api;

public interface IBacklogContract
{
    void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen);
}

internal static class BacklogContracts
{
    // A fresh disposable database per test. No live services, checkout, shell or provider.
    internal static void Run(string root,string schema,EngineeringProject project)
    {
        var tests=typeof(IBacklogContract).Assembly.GetTypes()
            .Where(t=>t.IsClass && typeof(IBacklogContract).IsAssignableFrom(t)).OrderBy(t=>t.Name,StringComparer.Ordinal);
        foreach(var type in tests)
        {
            if(!type.IsPublic || !type.IsSealed || type.Namespace is not null)
                throw new InvalidOperationException("Expected a public sealed contract in the global namespace.");
            var db=Path.Combine(root,Guid.NewGuid().ToString("N")+".db");
            OfficeStore? current=null;
            OfficeStore Reopen()
            {
                current?.Dispose();
                return current=new OfficeStore(db,schema,new DeterministicDemoAdapter());
            }
            try { ((IBacklogContract)Activator.CreateInstance(type)!).Verify(Reopen(),project,Reopen); }
            finally { current?.Dispose(); }
            Console.WriteLine("PASS backlog contract "+type.Name);
        }
    }
}
