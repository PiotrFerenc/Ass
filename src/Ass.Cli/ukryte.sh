#!/bin/bash
# Pokazuje ukryte pliki i katalogi (zaczynające się od kropki) w bieżącym folderze

find . -maxdepth 1 -name ".*" ! -name "." ! -name ".." -printf "%f\n" | sort
