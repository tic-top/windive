import ast
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ADVICE = ("wait for state with waits.until(condition); "
          "a simulated duration or a timer that must run out goes through waits.elapse(seconds); "
          "a hang guard is waits.HANG_S")


def dotted(node):
    if isinstance(node, ast.Attribute):
        return f"{dotted(node.value)}.{node.attr}"
    return node.id if isinstance(node, ast.Name) else ""


def number(node):
    return isinstance(node, ast.Constant) and type(node.value) in (int, float)


def fixed_waits(source):
    found = []
    for node in ast.walk(ast.parse(source)):
        if not isinstance(node, ast.Call):
            continue
        name, args = dotted(node.func), node.args
        sleeping = name in ("asyncio.sleep", "time.sleep", "sleep") and not (
            name != "time.sleep" and args and isinstance(args[0], ast.Constant) and args[0].value == 0)
        bounded = (name == "asyncio.wait_for" and len(args) > 1 and number(args[1])
                   or name == "asyncio.timeout" and args and number(args[0]))
        if sleeping or bounded:
            found.append((node.lineno, f"{node.lineno}: {ast.get_source_segment(source, node)}"))
    return [line for _, line in sorted(found)]


class FixedWaitTests(unittest.TestCase):
    def test_tests_wait_for_state_not_for_a_fixed_time(self):
        for path in sorted(HERE.glob("test*.py")):
            with self.subTest(path.name):
                self.assertEqual(fixed_waits(path.read_text()), [], f"{path.name}: {ADVICE}")

    def test_the_check_finds_each_kind_of_fixed_wait(self):
        source = ("import asyncio, time\nasync def f():\n    await asyncio.sleep(0.03)\n    await asyncio.sleep(0)\n"
                  "    time.sleep(1)\n    await asyncio.wait_for(x, 1)\n    await asyncio.wait_for(x, HANG_S)\n"
                  "    async with asyncio.timeout(5):\n        pass\n")
        self.assertEqual([line.split(":")[0] for line in fixed_waits(source)], ["3", "5", "6", "8"])


if __name__ == "__main__":
    unittest.main()
