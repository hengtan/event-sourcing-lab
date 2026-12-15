using Grpc.Core;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

public class StoreFaultsTests
{
    private const string PingTimeoutOnStart =
        "Error starting gRPC call. HttpRequestException: The HTTP/2 server didn't respond to a ping request within the configured KeepAlivePingDelay. (HttpProtocolError)";

    private const string PingTimeoutOnRead =
        "Error reading next message. HttpProtocolException: The HTTP/2 server didn't respond to a ping request within the configured KeepAlivePingDelay. (HttpProtocolError)";

    private static RpcException Rpc(StatusCode code, string detail = "") => new(new Status(code, detail));

    private static CancellationToken Cancelled()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        return source.Token;
    }

    [Theory]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unavailable)]
    public void A_deadline_or_a_dropped_connection_leaves_the_outcome_unknown(StatusCode code) =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(code), CancellationToken.None).ShouldBeTrue();

    [Theory]
    [InlineData(PingTimeoutOnStart)]
    [InlineData(PingTimeoutOnRead)]
    public void An_internal_error_from_a_keepalive_ping_the_store_stopped_answering_leaves_the_outcome_unknown(string detail) =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(StatusCode.Internal, detail), CancellationToken.None).ShouldBeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("Unexpected server error.")]
    public void Any_other_internal_error_is_a_fault_the_store_reported_and_stays_one(string detail) =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(StatusCode.Internal, detail), CancellationToken.None).ShouldBeFalse();

    [Fact]
    public void An_internal_error_from_a_connection_that_broke_under_the_call_leaves_the_outcome_unknown()
    {
        var broken = new RpcException(new Status(
            StatusCode.Internal,
            "Error starting gRPC call. HttpRequestException: Response ended prematurely.",
            new HttpRequestException("Response ended prematurely.", new IOException("The response ended prematurely."))));

        StoreFaults.LeavesOutcomeUnknown(broken, CancellationToken.None).ShouldBeTrue();
        StoreFaults.LeavesOutcomeUnknown(broken, Cancelled()).ShouldBeFalse();
    }

    [Fact]
    public void An_internal_error_the_store_sent_with_its_own_exception_underneath_stays_a_fault() =>
        StoreFaults.LeavesOutcomeUnknown(
            new RpcException(new Status(StatusCode.Internal, "Unexpected server error.", new InvalidOperationException("server"))),
            CancellationToken.None).ShouldBeFalse();

    [Fact]
    public void A_call_cancelled_underneath_a_caller_that_was_still_waiting_leaves_the_outcome_unknown() =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(StatusCode.Cancelled, "Call canceled by the client."), CancellationToken.None).ShouldBeTrue();

    [Theory]
    [InlineData(StatusCode.Cancelled)]
    [InlineData(StatusCode.DeadlineExceeded)]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.Internal)]
    public void A_call_the_caller_cancelled_itself_stays_a_cancellation(StatusCode code) =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(code, PingTimeoutOnStart), Cancelled()).ShouldBeFalse();

    [Theory]
    [InlineData(StatusCode.InvalidArgument)]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.NotFound)]
    [InlineData(StatusCode.FailedPrecondition)]
    [InlineData(StatusCode.Unknown)]
    public void A_definite_answer_from_the_store_is_not_an_unknown_outcome(StatusCode code) =>
        StoreFaults.LeavesOutcomeUnknown(Rpc(code, PingTimeoutOnStart), CancellationToken.None).ShouldBeFalse();

    [Fact]
    public void A_read_the_store_did_not_answer_is_a_store_unavailable_and_says_nothing_about_a_write()
    {
        var failed = StoreFaults.ReadFailed(StreamId.For("account", Guid.NewGuid()), Rpc(StatusCode.DeadlineExceeded));

        failed.ShouldBeOfType<StoreUnavailableException>();
        failed.ShouldNotBeAssignableTo<StoreOutcomeUnknownException>();
        failed.Message.ShouldNotContain("write");
        failed.Message.ShouldNotContain("append");
    }
}
