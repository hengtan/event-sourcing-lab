import importlib.util
import pathlib
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("ci_test_coverage", ROOT / "scripts" / "ci-test-coverage.py")
coverage = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(coverage)

PROMOTE = f"""  promote:
    needs: [images, e2e]
    if: {coverage.PROMOTE_IF}
    runs-on: ubuntu-latest
"""


def workflow(stack_line, wired):
    passed = """          images: ${{ needs.images.outputs.images }}
          fork: ${{ needs.images.outputs.fork }}
""" if wired else ""
    needs = "    needs: images\n" if wired else ""
    return f"""
jobs:
  images:
    runs-on: ubuntu-latest
  e2e:
{needs}    runs-on: ubuntu-latest
    steps:
      - uses: ./.github/actions/lab-stack
        with:
{stack_line}
{passed}{PROMOTE}"""


def stack_problems(text):
    return [problem for problem in coverage.image_problems(text) if "starts the full stack" in problem]


class ImageGuard(unittest.TestCase):
    def test_a_job_wired_to_the_images_job_passes(self):
        for line in ("          stack: full", "          stack: images", "          stack: full  # the whole lab", "          stack: 'images'   "):
            self.assertEqual(stack_problems(workflow(line, wired=True)), [], line)

    def test_a_stack_job_not_wired_to_the_images_job_is_caught_however_the_line_is_written(self):
        for line in ("          stack: full", "          stack: images", "          stack: full  # the whole lab", "          stack: full   ", "          stack: \"images\""):
            problems = stack_problems(workflow(line, wired=False))
            self.assertIn("job e2e starts the full stack but does not wait for the images job", problems, line)

    def test_the_infra_stack_needs_no_images(self):
        self.assertEqual(stack_problems(workflow("          stack: infra", wired=False)), [])


if __name__ == "__main__":
    unittest.main()
