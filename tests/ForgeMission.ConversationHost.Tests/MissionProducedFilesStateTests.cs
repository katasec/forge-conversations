using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Persistence;

namespace ForgeMission.ConversationHost.Tests;

public class MissionProducedFilesStateTests
{
    [Fact]
    public void References_survive_codec_and_old_state_defaults_to_null()
    {
        var state = Requested();
        var recovered = ConversationStateCodec.Deserialize(ConversationStateCodec.Serialize(state));
        Assert.Equal("continuation-reference", recovered.MissionHandsContinuationBodyJson);
        Assert.Equal("manifest-reference", recovered.MissionHandsProducedFilesBodyJson);
        Assert.Null(ConversationStateCodec.Deserialize("{}"u8.ToArray()).MissionHandsProducedFilesBodyJson);
    }

    [Theory]
    [InlineData("result")]
    [InlineData("cancel")]
    [InlineData("interrupt")]
    public void Existing_clear_transitions_clear_both_references(string outcome)
    {
        var state = Requested();
        ConversationFact fact = outcome switch
        {
            "result" => new HandsResultAccepted(Guid.NewGuid(), Guid.NewGuid(), "result", 1, Guid.NewGuid()),
            "cancel" => new HandsCancelled(Guid.NewGuid(), Guid.NewGuid(), "result", 1),
            "interrupt" => new HandsInterrupted(Guid.NewGuid(), Guid.NewGuid(), "result", "reason", 1, "attachment"),
            _ => throw new InvalidOperationException(),
        };
        state.Apply(new([], [fact], null));
        Assert.Null(state.MissionHandsRequestJson);
        Assert.Null(state.MissionHandsContinuationBodyJson);
        Assert.Null(state.MissionHandsProducedFilesBodyJson);
    }

    private static ConversationState Requested()
    {
        var state = new ConversationState();
        state.Apply(new([], [new HandsRequested("request", "continuation-reference", "manifest-reference")], null));
        return state;
    }
}
