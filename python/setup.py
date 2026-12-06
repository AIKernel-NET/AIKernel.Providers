from pathlib import Path
from runpy import run_path

from setuptools import setup
from setuptools.command.build_py import build_py
from setuptools.command.sdist import sdist


def restore():
    run_path(str(Path(__file__).resolve().with_name("restore_managed.py")))["restore_managed"]()


class BuildWithAssemblies(build_py):
    def run(self):
        restore()
        super().run()


class SourceWithAssemblies(sdist):
    def run(self):
        restore()
        super().run()


setup(cmdclass={"build_py": BuildWithAssemblies, "sdist": SourceWithAssemblies})
