using CoreWCF;
using Grpc.Core;

[ServiceContract(Namespace="urn:training")]
public interface IAvailability
{
    [OperationContract(Action="urn:training/GetAvailability", ReplyAction="*")]
    int GetAvailability(string resourceId);
}

public class AvailabilityService : IAvailability
{
    readonly Register register;
    internal AvailabilityService(Register register) => this.register = register;
    public int GetAvailability(string resourceId)
    {
        try { return register.Read(resourceId ?? "").GetAwaiter().GetResult(); }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        { throw new FaultException("Unknown course", new FaultCode("Client")); }
        catch (RpcException) { throw new FaultException("Capacity unavailable", new FaultCode("Server")); }
    }
}
