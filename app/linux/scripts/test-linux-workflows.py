"""Exercise the Linux workflow steps locally with stubbed external commands."""

import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml


ROOT = Path(__file__).resolve().parents[3]


def step(workflow: str, job: str, name: str) -> str:
    document = yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text())
    return next(s["run"] for s in document["jobs"][job]["steps"] if s["name"] == name)


class LinuxWorkflowTests(unittest.TestCase):
    def test_coverage_reuses_both_sets_of_release_harnesses(self):
        coverage = step("linux-ci.yml", "build-and-test", "Enforce production .NET line coverage")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for path in (
                "app/linux/scripts/run-dotnet-coverage.sh",
                ".github/scripts/check-dotnet-coverage.py",
                ".github/scripts/test-dotnet-coverage-policy.py",
            ):
                (root / path).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy(ROOT / path, root / path)
            for platform in ("linux", "shared-dotnet"):
                project = root / "app" / platform / f"{platform}.Tests"
                output = project / "bin/Release/net10.0"
                output.mkdir(parents=True)
                (project / f"{project.name}.csproj").touch()
                (output / f"{project.name}.dll").touch()

            stub = r"""
                dotnet() {
                    case "$*" in
                        "tool restore") return 0 ;;
                        *.dll) echo "RUN ${1##*/}" ;;
                        "tool run dotnet-coverage collect "*)
                            bash -c "$5" || return 1
                            echo '<coverage><packages><package name="HyperWhisper">
                                <classes><class filename="a.cs"><lines><line number="1" hits="1"/>
                                </lines></class></classes></package></packages></coverage>' > "$7" ;;
                        *) echo "Unexpected dotnet invocation: $*" >&2; return 1 ;;
                    esac
                }
                export -f dotnet
            """
            result = subprocess.run(
                ["bash", "-c", stub + coverage], cwd=root, env={}, text=True, capture_output=True
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("RUN linux.Tests.dll", result.stdout)
            self.assertIn("RUN shared-dotnet.Tests.dll", result.stdout)
            self.assertIn("COVERAGE PASS", result.stdout)

    def test_apt_signing_without_deployment_checks_only_the_signing_key(self):
        release = yaml.safe_load((ROOT / ".github/workflows/linux-release.yml").read_text())
        steps = release["jobs"]["build-package-release"]["steps"]
        signing = next(s for s in steps if "--list-secret-keys" in s.get("run", ""))
        ssh = next(s for s in steps if s["name"] == "Verify APT deployment credentials")
        self.assertEqual(signing["if"], "steps.release.outputs.require_apt_signature == 'true'")
        self.assertEqual(ssh["if"], "steps.release.outputs.deploy_apt == 'true'")
        build = next(s for s in steps if s["name"] == "Build release Rust core")
        self.assertLess(steps.index(signing), steps.index(build))
        self.assertLess(steps.index(ssh), steps.index(build))

    def test_apt_deployment_probes_ssh(self):
        preflight = step(
            "linux-release.yml", "build-package-release", "Verify APT deployment credentials"
        )
        with tempfile.TemporaryDirectory() as directory:
            env = dict(
                RUNNER_TEMP=directory, APT_SIGNING_KEY="signing",
                APT_SSH_PRIVATE_KEY="stub", APT_SSH_KNOWN_HOSTS="stub",
                APT_DEPLOY_USER="test", APT_DEPLOY_HOST="localhost", APT_DEPLOY_PATH=directory,
            )
            result = subprocess.run(
                ["bash", "-c", "ssh() { echo 'SSH probe'; }\n" + preflight],
                env=env, text=True, capture_output=True,
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("SSH probe", result.stdout)

    def test_apt_preflight_requires_a_secret_signing_key(self):
        preflight = step("linux-release.yml", "build-package-release", "Verify APT signing key")
        stub = r"""
            ssh() { exit 1; }
            gpgconf() { return 0; }
            gpg() {
                case " $* " in
                    *" --import "*) [[ "$APT_SIGNING_KEY" != invalid ]] ;;
                    *" --list-secret-keys "*)
                        if [[ "$APT_SIGNING_KEY" != public ]]; then
                            echo 'fpr:::::::::TEST:'
                        fi ;;
                    *" --detach-sign "*)
                        [[ "$*" == *"--local-user TEST "* && "$APT_SIGNING_KEY" == signing ]] ;;
                    *) return 1 ;;
                esac
            }
        """
        for key in ("invalid", "public", "encryption-only", "signing"):
            with self.subTest(key=key), tempfile.TemporaryDirectory() as directory:
                env = dict(RUNNER_TEMP=directory, APT_SIGNING_KEY=key, DEPLOY_APT="false")
                result = subprocess.run(
                    ["bash", "-c", stub + preflight], env=env, text=True, capture_output=True
                )
                self.assertEqual(
                    result.returncode == 0, key == "signing", result.stdout + result.stderr
                )


if __name__ == "__main__":
    unittest.main()
