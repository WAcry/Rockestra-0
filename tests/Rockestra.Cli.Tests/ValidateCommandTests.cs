using System.Text;

namespace Rockestra.Cli.Tests;

public sealed class ValidateCommandTests
{
    private static readonly Lock s_consoleLock = new();

    [Fact]
    public void Validate_without_manifest_is_schema_only()
    {
        var bundlePath = WriteTempJson("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "unknown_flow": {
                "slots": {
                  "unknown_slot": {
                    "calls": [
                      { "call_id": "c1", "use": "missing_module", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        try
        {
            var (exitCode, stderr) = Run("validate", bundlePath);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrEmpty(stderr), stderr);
        }
        finally
        {
            TryDelete(bundlePath);
        }
    }

    [Fact]
    public void Validate_with_manifest_uses_supplied_registry_and_catalog()
    {
        var bundlePath = WriteTempJson("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "unknown_slot": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true }
                    ]
                  }
                }
              },
              "unknown_flow": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "missing_module", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": []
        }
        """);

        var manifestPath = WriteTempJson("""
        {
          "flows": {
            "f1": { "slots": [ "cg" ] }
          },
          "modules": [ "add" ]
        }
        """);

        try
        {
            var (exitCode, stderr) = Run("validate", bundlePath, "--manifest", manifestPath);

            Assert.Equal(1, exitCode);
            Assert.Contains("RK2001", stderr);
            Assert.Contains("RK2002", stderr);
            Assert.Contains("RK2003", stderr);
        }
        finally
        {
            TryDelete(bundlePath);
            TryDelete(manifestPath);
        }
    }

    [Fact]
    public void Validate_accepts_supported_overlay_selector_schema()
    {
        var bundlePath = WriteTempJson("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": { "experiment_layer": "exp1", "variant": "treatment" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        try
        {
            var (exitCode, stderr) = Run("validate", bundlePath);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrEmpty(stderr), stderr);
        }
        finally
        {
            TryDelete(bundlePath);
        }
    }

    [Fact]
    public void Validate_output_is_overlay_order_insensitive()
    {
        var bundlePath1 = WriteTempJson("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "emergency",
              "overlay_id": "o2",
              "selector": { "env": "prod" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": { "variant": "treatment" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        var bundlePath2 = WriteTempJson("""
        {
          "base": {
            "format_version": 1,
            "artifact_id": "a1",
            "flows": {
              "f1": {
                "slots": {
                  "cg": {
                    "calls": [
                      { "call_id": "c1", "use": "add", "enabled": true }
                    ]
                  }
                }
              }
            }
          },
          "overlays": [
            {
              "layer": "experiment",
              "overlay_id": "o1",
              "selector": { "variant": "treatment" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            },
            {
              "layer": "emergency",
              "overlay_id": "o2",
              "selector": { "env": "prod" },
              "flows": {
                "f1": {
                  "slots": {
                    "cg": {
                      "call_overrides": {
                        "c1": { "enabled": false }
                      }
                    }
                  }
                }
              }
            }
          ]
        }
        """);

        try
        {
            var (exitCode1, stderr1) = Run("validate", bundlePath1);
            var (exitCode2, stderr2) = Run("validate", bundlePath2);

            Assert.Equal(1, exitCode1);
            Assert.Equal(1, exitCode2);
            Assert.Equal(stderr1, stderr2);
            Assert.Contains("RK1201", stderr1);
        }
        finally
        {
            TryDelete(bundlePath1);
            TryDelete(bundlePath2);
        }
    }

    private static (int ExitCode, string Stderr) Run(params string[] args)
    {
        lock (s_consoleLock)
        {
            var originalOut = Console.Out;
            var originalError = Console.Error;

            try
            {
                using var stdout = new StringWriter(new StringBuilder());
                using var stderr = new StringWriter(new StringBuilder());

                Console.SetOut(stdout);
                Console.SetError(stderr);

                var exitCode = Rockestra.Cli.Program.Main(args);
                return (exitCode, stderr.ToString());
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalError);
            }
        }
    }

    private static string WriteTempJson(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rockestra-cli-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json, Encoding.UTF8);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}

