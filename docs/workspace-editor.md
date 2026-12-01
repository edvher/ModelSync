# The workspace editor

A page of the web frontend (`#/editor`, navigation: *Editor*) for working
with the server by hand: create and remove workspaces, change models and
metamodels in them, produce conflicts, and merge — without writing an SDK
client.

```bash
dotnet run --project src/ModelSync.Server          # http://localhost:5000  →  Editor
dotnet run --project src/ModelSync.Server -- --seed-demo   # the same, with the Car Power Window demo loaded
```

![The editor: alice is behind the public branch and her update will meet three conflicts](figures/workspace-editor.png)

Everything the page does is a call of the ordinary workspace API. An edit is
**one native operation** on that workspace's branch, validated by
`ModelService` exactly as an SDK client's would be; a merge is the native
`Update` / `Commit`. The page adds no second way to change a model.

## The page

**Workspaces.** Every workspace with its state (*in sync*, *can commit*,
*needs update*), its unpublished and incoming operations, and

- **Create workspace** — a new branch at the current public head,
- **left / right** — which workspace each of the two panes shows,
- **Discard changes** — drops the unpublished operations; the workspace
  starts again at the public head,
- **Delete** — removes the workspace. What it committed is public history and
  stays; what it had not committed is discarded (the page asks first).

A workspace cannot be renamed: its id is recorded in every operation it
authored. The public workspace `P` can be shown in a pane but not edited — it
changes only through commits.

**Two panes.** Each pane is one workspace. Elements are grouped as *types*
(elements used as the type of others — the metamodel), *instances of* each
type, and elements without a type. Types are ordinary elements, so a
metamodel is edited with the same controls as a model:

| To do this | Use | Operation sent |
|---|---|---|
| add an element | *New element*: name, optional id, optional type | `CreateElement` (+ `SetProperty name`) |
| add an instance of a type | **+ instance** on the type element | `CreateElement` with that type |
| delete / bring back an element | **Delete** / **Re-create** (with *show deleted*) | `DeleteElement` / `CreateElement` with the same id |
| change or clear a single value | edit the field, **Set** or Enter / **Unset** | `SetProperty` / `UnsetProperty` |
| change a set | **Add**, × on a member | `AddSetItem` / `RemoveSetItem` |
| change a map | **Put**, × on an entry | `PutMapEntry` / `RemoveMapEntry` |
| change a list | **Insert** with its anchor (*at the start* / *after …*), ↑ ↓, × | `InsertListItem` (a move re-inserts the same item) / `RemoveListItem` |
| add a property | **+ property**: name, kind (single, set, map, list), first value | the first operation of that kind |

A value is text, a number, true/false or a reference to an element. A list
position is always an anchor — "after this item" — never an index, because
that is what is synchronized. A deleted element is a tombstone: with *show
deleted* it is listed with the values it retains, and removed list items are
shown struck through in their place.

A yellow bar marks a property that differs from the other pane; badges say
when an element exists or is deleted only on one side.

**Between the two workspaces.** The conflicts the native detector reports on
their current heads, before anyone merges — it updates after every edit.

**Merging.** A pane's head shows what the workspace can do next:

- *Commit n operation(s)* — when it is not behind the public branch,
- *Update · pull n* — when it is behind and nothing needs a choice,
- *Update · ‹workspace› wins* / *Update · public wins* — when the update will
  meet a conflict that needs a winner; the conflicts are listed with both
  operations. *decide one by one* opens the merge workbench for the same
  workspace.

After an update the pane lists the conflicts it met and the resolution
operations it appended. *Unpublished operations* and *Incoming from the
public branch* show the two deltas as operations.

## Making a conflict by hand

1. Create two workspaces (the page offers *create alice and bob*).
2. In `alice`, add an element, commit; in `bob`, update. Both now have it.
3. Change the same property in both panes. The conflict appears under
   *alice ↔ bob*.
4. Commit one side. The other now *needs update*, and its pane lists the
   conflict it will meet. Choose a winner — or update in the merge workbench.
5. Commit the updated workspace and update the first one: both converge.

## Conflict recipes

*Create a conflict with one click* prepares one of these on the two private
workspaces shown in the panes. A recipe publishes a fresh element (`demo-1`,
`demo-2`, …) through a temporary workspace, lets both workspaces pull it, and
applies one edit on each side. It merges nothing — committing and updating
are left to you.

| Recipe | Left does | Right does | Native detector |
|---|---|---|---|
| Both change the same value | sets `name` | sets `name` to something else | real · SingleValue |
| Both set the same value | sets `name` | sets the same `name` | pseudo · SingleValue |
| Different properties | sets `name` | sets `unit` | no conflict |
| Delete against modify | deletes the element | renames it | real · ElementExistence |
| Both delete | deletes the element | deletes it | pseudo · ElementExistence |
| Remove against add of one member | removes a set member | adds the same member | pseudo · SetMembership |
| Both change the same key | puts `hours[mon]` | puts another value for `hours[mon]` | real · MapEntry |
| Both insert at the same position | inserts after `open` | inserts after `open` | real · ListOrder |
| Both move the same item | moves `open` behind `close` | moves `open` behind `done` | real · ListOrder |
| Insert after an item the other side removed | removes `open` | inserts after `open` | real · ListAnchorDeleted |
| Insert after an item the other side moved | moves `open` | inserts after `open` | real · ListAnchorMoved |
| Type deleted, instance created | deletes a type element | creates an instance of it | no conflict |

The last column is what the recipe declares; `ARecipe_ProducesWhatItSaysItProduces`
checks every row against the unmodified detector and that the merge converges
under both winner strategies. The page prints what the detector actually
reports after each run. The last recipe is deliberately one the syntactic
detector cannot see: the merge leaves an instance whose type is a tombstone.

A recipe refuses to run while one of the two workspaces has a conflict with
the public branch that needs a winner: pulling the base element would merge
that conflict with a default strategy behind your back.

## The API behind it

| Request | Does |
|---|---|
| `POST /api/workspaces` `{ "id": "carol" }` | creates a workspace (201; 409 if it exists) |
| `DELETE /api/workspaces/{id}` | removes it; answers with the discarded operations |
| `POST /api/workspaces/{id}/reset` | discards its unpublished operations |
| `GET /api/editor/{id}` | the workspace as structure: elements (tombstones included) with typed properties, unpublished and incoming operations, the conflicts an update would meet |
| `POST /api/workspaces/{id}/operations` | applies operations in order (below) |
| `POST /api/workspaces/{id}/update?strategy=ChildWins\|ParentWins` | the native update; answers with the conflicts met and the resolutions appended |
| `POST /api/workspaces/{id}/commit` | the native commit |
| `GET /api/editor-recipes`, `POST /api/editor-recipes/{recipe}?left=&right=` | the recipes |

```bash
curl -X POST localhost:5000/api/workspaces/alice/operations -H 'Content-Type: application/json' -d '{
  "operations": [
    { "type": "CreateElement",  "element": "math", "elementType": "Course" },
    { "type": "SetProperty",    "element": "math", "property": "credits", "value": { "kind": "Integer", "content": "6" } },
    { "type": "AddSetItem",     "element": "math", "property": "tags",    "value": { "kind": "String",  "content": "core" } },
    { "type": "PutMapEntry",    "element": "math", "property": "hours", "key": "mon", "value": { "kind": "String", "content": "9-11" } },
    { "type": "InsertListItem", "element": "math", "property": "topics", "after": null, "value": { "kind": "String", "content": "algebra" } }
  ] }'
```

Operation types are the ten native ones; value kinds are `String`, `Integer`,
`Double`, `Boolean`, `Reference`, `Json`. An `InsertListItem` without `item`
gets a fresh item id; with the id of an existing item it moves that item. A
refused operation answers 400 with the service's reason; operations before it
in the same request stay applied — an edit is an operation, not a
transaction.

## What it does not do

- No authentication and no per-user ownership: anyone who reaches the server
  can edit or delete any workspace. It is a tool for a local or trusted
  setup.
- It does not push changes to a connected SDK client's workspace view:
  deleting or resetting a workspace a client is working in leaves that client
  with a stale replica until it checks out again.
- No schema: the editor offers the four native property kinds and enforces
  no type, multiplicity or containment rule — the core has none.
- The page reloads its data after each action and with *Refresh*; it does not
  follow changes made elsewhere live.
- Per-conflict decisions are not made here but in the merge workbench.
