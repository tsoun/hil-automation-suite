using Xunit;

namespace HilAutomationSuite.Tests
{
    // The lab's addresses come from the environment or .env, never from
    // the repository.
    public class LabEnvironmentTests
    {
        [Fact]
        public void The_env_file_format_is_parsed()
        {
            var values = LabEnvironment.Parse(new[]
            {
                "# comment",
                "",
                "HIL_IEC_IP=10.1.2.3",
                "  HIL_MODBUS_IP = 10.1.2.4   # the meter",
                "export HIL_SIMULATOR_IP=\"10.1.2.5\"",
                "QUOTED='a # b'",
                "no equals sign",
                "=no key",
            });

            Assert.Equal("10.1.2.3", values["HIL_IEC_IP"]);
            Assert.Equal("10.1.2.4", values["HIL_MODBUS_IP"]);
            Assert.Equal("10.1.2.5", values["HIL_SIMULATOR_IP"]);
            Assert.Equal("a # b", values["QUOTED"]);
            Assert.Equal(4, values.Count);
        }

        [Fact]
        public void An_environment_variable_wins_over_the_fallback()
        {
            // A key of its own, so other tests are not affected.
            string key = "HIL_TEST_" + Guid.NewGuid().ToString("N");

            Assert.Equal("fallback", LabEnvironment.Get(key, "fallback"));

            Environment.SetEnvironmentVariable(key, " 10.9.8.7 ");

            try
            {
                Assert.Equal("10.9.8.7", LabEnvironment.Get(key, "fallback"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(key, null);
            }
        }

        [Fact]
        public void The_tests_never_read_the_lab_env_file()
        {
            // Only the GUI build copies .env next to its .exe. A copy in the
            // runner's or Core's output would reach this folder too, and a
            // test that forgot an address would then talk to the lab.
            Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, LabEnvironment.FileName)));
            Assert.Null(LabEnvironment.FilePath);
        }
    }
}
