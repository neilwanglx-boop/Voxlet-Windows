r"""Checks "learn from your edits" against the table in the Mac spec, plus the extra cases the Windows version added.

    python tests\learn\acceptance.py [path\to\Voxlet.exe]

Defaults to artifacts\publish\Voxlet.exe. Exit code 1 if any case fails.
"""
import os
import subprocess
import sys
import tempfile

EXE = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "..", "..", "artifacts", "publish", "Voxlet.exe")

# (original, edited, translated, expected text that must appear in the output)
FIND = [
    ("图书管", "图书馆", False, "学：书管 → 书馆"),
    ("博勿馆", "博物馆", False, "学：博勿馆 → 博物馆"),
    ("田点", "甜点", False, "学：田点 → 甜点"),
    ("我在学思维复编程", "我在学Swift编程", False, "学：思维复 → Swift"),
    ("我们用思维复开发应用", "我们用Swift开发应用", False, "学：思维复 → Swift"),
    ("请查一下ZX一的状态", "请查一下ZX1的状态", False, "学：ZX1（参考词）"),
    ("我们用java script系统", "我们用JavaScript系统", False, "学：java script → JavaScript"),
    ("我们用swt写的", "我们用Swift写的", False, "学：swt → Swift"),
    ("我在用swift写代码", "我在用Swift写代码", False, "学：Swift（参考词）"),
    ("Please update the example in java script before the workshop tomorrow",
     "Please update the example in JavaScript before the workshop tomorrow", True, "学：JavaScript（参考词）"),
    ("Please ask the team at mozilla to check the example today",
     "Please ask the team at Mozilla to check the example today", True, "学：Mozilla（参考词）"),
    ("他说明天来", "她说明天来", False, "same-sounding grammar"),
    ("跑的很快", "跑得很快", False, "same-sounding grammar"),
    ("三点开会", "四点开会", False, "a number was changed"),
    ("那个方案不错", "这个方案不错", False, "sounds too different"),
    ("我觉得这个方案不太好我们换一个吧", "这个方案还可以，就先这样定了", False, "looks like a rewrite"),
    ("明天开会", "明天下午开会", False, "Only added or removed"),
    ("思维复的书到了", "Swift的书到了", False, "looks like a rewrite"),
    ("the meeting is today", "The meeting is today", True, "only the capitals changed"),
    ("I think their right", "I think there right", True, "changed to an ordinary word"),
    # A measure-word example: a measure word next to a lone changed character is not a word to learn.
    ("然后我改成了这个层，并且被记录了", "然后我改成了这个仓，并且被记录了", False, "only one character"),
    # Added for Windows: things that are never words, whatever they sound like.
    ("订单日期是2026-11-08这一天", "订单日期是2026-11-09这一天", False, "number or an ID"),
    ("这个哈希是a1b2c3d4e5的那个", "这个哈希是a1b2c3d4e6的那个", False, "number or an ID"),
    ("打开a.com这个网站", "打开b.com这个网站", False, "path, address or code"),
    ("文件在foo_bar目录下面的", "文件在foo_baz目录下面的", False, "path, address or code"),
    ("发到abc@example.com这个邮箱", "发到abd@example.com这个邮箱", False, "path, address or code"),
    ("The example came from mozilla.", "The example came from Mozilla.", True, "学：Mozilla（参考词）"),
    # Upgraded Chinese-phonetic → ordinary English term detection (and negative translation guards).
    ("帮我查一下这个漏的的情况", "帮我查一下这个load的情况", False, "学：漏的 → load"),
    ("这条线和那个卖纸对不上", "这条线和那个match的对不上", False, "学：卖纸 → match"),
    ("这里有个波托内克要解决", "这里有个bottleneck要解决", False, "学：波托内克 → bottleneck"),
    ("我们明天开始讨论方案", "我们明天start讨论方案", False, "doesn't look like a misheard word"),
    ("请帮我看一下电脑配置", "请帮我看一下computer配置", False, "doesn't look like a misheard word"),
]

# (word, dictated text, expected output)
FIX = [
    ("Swift", "我在学思维复编程", "规则：思维复 → Swift"),
    ("图书馆", "我们下午去图书管看书", "规则：图书管 → 图书馆"),
    ("JavaScript", "我们用java script系统", "规则：java script → JavaScript"),
    ("Kubernetes", "今天开会讨论预算", "只加参考词：Kubernetes"),
]


def run(*args):
    done = subprocess.run([EXE, *args], capture_output=True, encoding="utf-8", timeout=60)
    return (done.stdout + done.stderr).strip()


failures = 0
for original, edited, translated, expected in FIND:
    output = run("--learn-test", original, edited, *(["--translated"] if translated else []))
    good = expected in output
    failures += not good
    print(("ok  " if good else "FAIL"), f"{original} ⇒ {edited}  [{output.replace(chr(10), ' | ')}]" + ("" if good else f"  expected: {expected}"))

for word, dictated, expected in FIX:
    output = run("--learn-fix", word, dictated)
    good = expected in output
    failures += not good
    print(("ok  " if good else "FAIL"), f"{word} / {dictated}  [{output}]" + ("" if good else f"  expected: {expected}"))

total = len(FIND) + len(FIX)
print(f"\n{total - failures} of {total} passed")

# Counting, turning down and merging, in a scratch data folder so the real vocabulary is never touched.
with tempfile.TemporaryDirectory() as scratch:
    environment = {**os.environ, "VOXLET_DATA_DIR": scratch}
    for arguments in (["--learn-store-test"], ["--learn-store-test", "--reload"]):
        done = subprocess.run([EXE, *arguments], capture_output=True, encoding="utf-8", timeout=60, env=environment)
        print((done.stdout + done.stderr).strip())
        failures += done.returncode != 0

sys.exit(1 if failures else 0)
