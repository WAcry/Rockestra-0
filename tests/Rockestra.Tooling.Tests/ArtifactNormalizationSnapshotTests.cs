using Rockestra.Core.Testing;

namespace Rockestra.Tooling.Tests;

public sealed class ArtifactNormalizationSnapshotTests
{
    [Fact]
    public void Normalize_is_stable_snapshot()
    {
        var input = CreateBundleInput();
        var normalized = ArtifactBundleJson.Normalize(input);

        GoldenFile.AssertEqual(
            normalized,
            "Snapshots/ArtifactNormalizationSnapshotTests.Bundle.golden.json");
    }

    [Fact]
    public void Normalize_is_input_order_insensitive()
    {
        var canonical = ArtifactBundleJson.Normalize(CreateBundleInput());
        var shuffled = ArtifactBundleJson.Normalize(CreateShuffledBundleInput());

        Assert.Equal(canonical, shuffled);
    }

    private static string CreateBundleInput() => """
    {
      "base": {
        "format_version": 1,
        "artifact_id": "demo_base_2026_01_18",
        "flows": {
          "homefeed": {
            "slots": {
              "candidate_generators": {
                "max_concurrency": 8,
                "default_timeout_ms": 80,
                "calls": [
                  {
                    "call_id": "cg_trending",
                    "use": "rec_model_based_cg",
                    "enabled": true,
                    "args": { "model_url": "s3://m/trending", "top_k": 200 },
                    "policies": { "timeout_ms": 60, "retry": { "max_attempts": 2 } }
                  },
                  {
                    "call_id": "cg_following",
                    "use": "rec_following_cg",
                    "enabled": true,
                    "args": { "max_following": 200 },
                    "policies": { "timeout_ms": 50 }
                  },
                  {
                    "call_id": "cg_video",
                    "use": "rec_model_based_cg",
                    "enabled": true,
                    "args": { "model_url": "s3://m/video_v1", "top_k": 150 },
                    "policies": { "timeout_ms": 70 }
                  }
                ]
              },
              "candidate_filters": {
                "steps": [
                  {
                    "step_id": "filter_seen",
                    "use": "rec_filter_seen",
                    "enabled": true,
                    "args": { "max_seen_days": 30 }
                  },
                  {
                    "step_id": "filter_quality",
                    "use": "rec_filter_quality",
                    "enabled": true,
                    "args": { "min_score": 0.2 }
                  }
                ]
              }
            }
          },
          "search": {
            "slots": {
              "search_pipeline": {
                "steps": [
                  { "step_id": "parse", "use": "search_parse_query", "enabled": true, "args": { "enable_spell_correction": true } },
                  { "step_id": "recall", "use": "search_recall", "enabled": true, "args": { "recall_limit": 500 }, "policies": { "timeout_ms": 120, "retry": { "max_attempts": 2 } } },
                  { "step_id": "rank", "use": "search_rank", "enabled": true, "args": { "model_url": "s3://m/rank_v3" }, "policies": { "timeout_ms": 80, "hedge": { "delay_ms": 30, "max_hedges": 1 } } }
                ]
              }
            }
          }
        }
      },
      "overlays": [
        {
          "layer": "experiment",
          "overlay_id": "exp_homefeed_video_v2",
          "selector": { "experiment_layer": "homefeed_video", "variant": "treatment" },
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "call_overrides": {
                    "cg_video": {
                      "enabled": false
                    },
                    "cg_video_v2": {
                      "use": "rec_model_based_cg",
                      "enabled": true,
                      "args": { "model_url": "s3://m/video_v2", "top_k": 180 },
                      "policies": { "timeout_ms": 70 }
                    }
                  }
                }
              }
            }
          }
        },
        {
          "layer": "qos",
          "overlay_id": "qos_tier3",
          "selector": { "qos_tier": "tier3" },
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "max_concurrency": 2,
                  "call_overrides": {
                    "cg_video": { "enabled": false }
                  }
                }
              }
            }
          }
        },
        {
          "layer": "emergency",
          "overlay_id": "emergency_disable_video_v2",
          "ttl_seconds": 3600,
          "operator": "oncall@rec",
          "reason": "video model p99 regression",
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "call_overrides": {
                    "cg_video_v2": { "enabled": false }
                  }
                }
              }
            }
          }
        }
      ]
    }
    """;

    private static string CreateShuffledBundleInput() => """
    {
      "overlays": [
        {
          "overlay_id": "qos_tier3",
          "selector": { "qos_tier": "tier3" },
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "call_overrides": {
                    "cg_video": { "enabled": false }
                  },
                  "max_concurrency": 2
                }
              }
            }
          },
          "layer": "qos"
        },
        {
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "call_overrides": {
                    "cg_video_v2": {
                      "args": { "top_k": 180, "model_url": "s3://m/video_v2" },
                      "policies": { "timeout_ms": 70 },
                      "enabled": true,
                      "use": "rec_model_based_cg"
                    },
                    "cg_video": {
                      "enabled": false
                    }
                  }
                }
              }
            }
          },
          "selector": { "variant": "treatment", "experiment_layer": "homefeed_video" },
          "overlay_id": "exp_homefeed_video_v2",
          "layer": "experiment"
        },
        {
          "layer": "emergency",
          "overlay_id": "emergency_disable_video_v2",
          "flows": {
            "homefeed": {
              "slots": {
                "candidate_generators": {
                  "call_overrides": {
                    "cg_video_v2": { "enabled": false }
                  }
                }
              }
            }
          },
          "reason": "video model p99 regression",
          "operator": "oncall@rec",
          "ttl_seconds": 3600
        }
      ],
      "base": {
        "flows": {
          "search": {
            "slots": {
              "search_pipeline": {
                "steps": [
                  { "args": { "enable_spell_correction": true }, "enabled": true, "use": "search_parse_query", "step_id": "parse" },
                  { "policies": { "retry": { "max_attempts": 2 }, "timeout_ms": 120 }, "args": { "recall_limit": 500 }, "enabled": true, "use": "search_recall", "step_id": "recall" },
                  { "use": "search_rank", "step_id": "rank", "enabled": true, "policies": { "hedge": { "max_hedges": 1, "delay_ms": 30 }, "timeout_ms": 80 }, "args": { "model_url": "s3://m/rank_v3" } }
                ]
              }
            }
          },
          "homefeed": {
            "slots": {
              "candidate_filters": {
                "steps": [
                  {
                    "use": "rec_filter_seen",
                    "enabled": true,
                    "step_id": "filter_seen",
                    "args": { "max_seen_days": 30 }
                  },
                  {
                    "args": { "min_score": 0.2 },
                    "step_id": "filter_quality",
                    "enabled": true,
                    "use": "rec_filter_quality"
                  }
                ]
              },
              "candidate_generators": {
                "calls": [
                  {
                    "policies": { "retry": { "max_attempts": 2 }, "timeout_ms": 60 },
                    "args": { "top_k": 200, "model_url": "s3://m/trending" },
                    "enabled": true,
                    "use": "rec_model_based_cg",
                    "call_id": "cg_trending"
                  },
                  {
                    "args": { "max_following": 200 },
                    "enabled": true,
                    "use": "rec_following_cg",
                    "call_id": "cg_following",
                    "policies": { "timeout_ms": 50 }
                  },
                  {
                    "use": "rec_model_based_cg",
                    "enabled": true,
                    "call_id": "cg_video",
                    "args": { "top_k": 150, "model_url": "s3://m/video_v1" },
                    "policies": { "timeout_ms": 70 }
                  }
                ],
                "default_timeout_ms": 80,
                "max_concurrency": 8
              }
            }
          }
        },
        "artifact_id": "demo_base_2026_01_18",
        "format_version": 1
      }
    }
    """;
}

