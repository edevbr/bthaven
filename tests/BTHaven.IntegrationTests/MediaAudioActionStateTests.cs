using BTHaven_App;

namespace BTHaven.IntegrationTests;

public sealed class MediaAudioActionStateTests
{
    [Fact]
    public void Confirmed_target_activates_even_without_a_reported_audio_category()
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: true,
            supportsMedia: false,
            allowRediscovery: false,
            disposed: false);

        Assert.Equal(MediaAudioActionKind.Activate, state.Kind);
        Assert.True(state.Enabled);
    }

    [Fact]
    public void Failed_query_recovers_into_rediscovery_for_an_uncategorised_device()
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: false,
            supportsMedia: false,
            allowRediscovery: true,
            disposed: false);

        Assert.Equal(MediaAudioActionKind.Rediscover, state.Kind);
        Assert.True(state.Enabled);
    }

    [Fact]
    public void Media_device_without_a_target_rediscovers_instead_of_dead_ending()
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: false,
            supportsMedia: true,
            allowRediscovery: false,
            disposed: false);

        Assert.Equal(MediaAudioActionKind.Rediscover, state.Kind);
        Assert.True(state.Enabled);
    }

    [Fact]
    public void A_target_without_a_windows_link_waits_instead_of_making_the_pc_call_the_phone()
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: true,
            supportsMedia: false,
            allowRediscovery: false,
            disposed: false,
            hasMediaLink: false);

        Assert.Equal(MediaAudioActionKind.AwaitConnection, state.Kind);
        Assert.False(state.Enabled);
    }

    [Fact]
    public void Unsupported_device_without_a_target_is_unavailable_and_disabled()
    {
        var state = MediaAudioActionState.Resolve(
            hasConfirmedTarget: false,
            supportsMedia: false,
            allowRediscovery: false,
            disposed: false);

        Assert.Equal(MediaAudioActionKind.Unavailable, state.Kind);
        Assert.False(state.Enabled);
    }

    [Fact]
    public void Target_evidence_takes_precedence_over_rediscovery_eligibility()
    {
        foreach (var supportsMedia in new[] { false, true })
        {
            foreach (var allowRediscovery in new[] { false, true })
            {
                var state = MediaAudioActionState.Resolve(
                    hasConfirmedTarget: true,
                    supportsMedia,
                    allowRediscovery,
                    disposed: false);

                Assert.Equal(MediaAudioActionKind.Activate, state.Kind);
            }
        }
    }

    [Fact]
    public void Enabled_agrees_with_the_resolved_kind_while_running()
    {
        foreach (var hasConfirmedTarget in new[] { false, true })
        {
            foreach (var supportsMedia in new[] { false, true })
            {
                foreach (var allowRediscovery in new[] { false, true })
                {
                    var state = MediaAudioActionState.Resolve(
                        hasConfirmedTarget,
                        supportsMedia,
                        allowRediscovery,
                        disposed: false);

                    Assert.Equal(state.Kind != MediaAudioActionKind.Unavailable, state.Enabled);
                }
            }
        }
    }

    [Fact]
    public void Shutdown_disables_every_action()
    {
        foreach (var hasConfirmedTarget in new[] { false, true })
        {
            foreach (var supportsMedia in new[] { false, true })
            {
                foreach (var allowRediscovery in new[] { false, true })
                {
                    var state = MediaAudioActionState.Resolve(
                        hasConfirmedTarget,
                        supportsMedia,
                        allowRediscovery,
                        disposed: true);

                    Assert.False(state.Enabled);
                }
            }
        }
    }
}
