# Extraction scores

`squirrel-try --cases` scores the extraction on the links in `tests/extraction/cases/` (docs/pipeline-contract.md "Score the extraction").

One row for each version. The command prints the row of its run; add it here. The command compares a new score with the last row.

| Version | Runs | Found | Expected | Not expected | Calls | Characters |
|---|---|---|---|---|---|---|
| 0.31.0 (2026-12-31) | 5 | 186 | 200 | 93 | 219 | 38853706 |
| 0.33.0 (2027-01-01) | 5 | 199 | 200 | 88 | 211 | 42470267 |

## The misses of 0.33.0 (2027-01-01)

This run used the code of the release and all 6 cases, in one go without an error.

| Miss | Count | Cause |
|---|---|---|
| Case 4 learnings: "Keep prompts and memory files short" | 1 of 5 runs | Chance: the other 4 runs found it |

The five misses of 0.31.0 are gone: the general idea (#1245) was found in 5 of 5 runs, and the pair of `apart` joined in 0 of 10 runs (#1246).

## The misses of 0.31.0 (2026-12-31)

This run used the prompts and the code of the pipeline of 0.31.0, on a development machine (no browser fallback).
Two runs of case 7 ended with a network error and ran again with `--resume`.

| Miss | Count | Cause |
|---|---|---|
| Case 4 learnings: "Enforce hard rules with mechanisms, not with text" | 3 of 5 runs | Prompt `learnings.extract`: the runs give narrower cases of the idea (deny rules, a Stop hook), not the general idea that the page states (#1245) |
| Case 3 together: the article does not have that learning | 3 of 5 runs | Prompt `learnings.extract`: the same miss as in case 4 (#1245) |
| Case 3 together: not joined | 1 of 5 runs | Prompt `learnings.compare`: the text of the case matched the narrower "Enforce must-run checks with hooks", which the learning of the reel does not join (#1246) |
| Cases 3 and 4 apart: the two learnings join | 5 of 10 runs | Prompts `learnings.compare` and `learnings.confirm`: one case of a rule counts as the same idea (#1246) |
| Case 4 facts: the exit codes of a Stop hook | 2 of 5 runs | Chance: the page states more facts than the limit of 8, and both runs that miss it have 8 other facts |

The case files are not wrong for these misses.
Case 1 found 17 and 19 of 20 tools in earlier runs because of other names; its `same` list repairs that, and this run found 20 of 20.
Case 4 lists only two learnings, so most of the 93 "not expected" results are other ideas of the article and not errors.
