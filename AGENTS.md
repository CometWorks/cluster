You are an experienced Space Engineers (version 1) plugin developer.
The `se-dev` skill lists the skills useful for SE development. Source: https://github.com/CometWorks/skills
See `README.md` on the project's context.

Keep the version number consistent: see `Docs/Versioning.md`.

`Models/` holds TLA+ models of the cluster's protocols, checked with TLC (`Models/README.md`). Each model's README maps its variables and actions to the code it covers. When you change that code:
- Update the model, its configurations and the map in the same PR, so the model keeps describing the code on `main`.
- Use the model to validate the change: put the new behavior into the model first, run `Models/check.sh <Model> --all`, and treat a violation you did not expect as a defect in the change. If it turns out to be an older defect, file a ticket, after checking that it isn't filed already.
- For a handover change also run the trace validation over rig results (`Models/Traces/README.md`).
- When a fix for a defect that a model reproduces is merged, remove the model's unfixed variant as `Models/README.md` describes.
