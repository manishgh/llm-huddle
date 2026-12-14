import json
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import Mock
from uuid import uuid4

from llm_huddle.antigravity_projects import desktop_default, existing_project
from llm_huddle.sessions import Sessions


class AntigravityProjectTests(unittest.TestCase):
    def test_project_identity_and_followup_launch(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            configs = root / "config/projects"
            configs.mkdir(parents=True)
            index = root / "antigravity/conversation_summaries.db"
            index.parent.mkdir()
            workspace = root / "shared folder"
            binding = dict(WorkspacePath=str(workspace), BindingId=uuid4().hex)
            sessions = Mock()
            Sessions.native(sessions, "antigravity", "project", str(workspace), None,
                            "Setup", "host-project-" + binding["BindingId"])
            args = sessions.start.call_args.kwargs["native"][3]
            self.assertEqual(args[:2], ["--new-project", "--prompt-interactive"])
            self.assertIn(binding["BindingId"], args[2])

            def project(path, git=False, **extra):
                pid = str(uuid4())
                resource = {"folderUri": path.as_uri()}
                if git:
                    resource = {"gitFolder": resource}
                (configs / (pid + ".json")).write_text(json.dumps(
                    dict(id=pid, name="Original", projectResources=dict(resources=[resource]), **extra)))
                return pid

            with closing(sqlite3.connect(index)) as db:
                db.executescript("CREATE TABLE conversation_summaries(project_id,conversation_id);"
                                 "CREATE TABLE conversations_fts(conversation_id,user_body);")

                def chat(pid, message):
                    cid = str(uuid4())
                    db.execute("INSERT INTO conversation_summaries VALUES(?,?)", (pid, cid))
                    db.execute("INSERT INTO conversations_fts VALUES(?,?)", (cid, message))
                    db.commit()
                    return cid

                parent = project(workspace, git=True)
                chat(project(workspace, sidecar={"sidecarId": "helper"}), args[2])
                chat(project(root / "different"), args[2])
                self.assertEqual(existing_project(workspace, "Original", root), parent)
                Sessions.native(sessions, "antigravity", "new", str(workspace), parent, "Setup",
                                "host-project-" + binding["BindingId"])
                self.assertEqual(sessions.start.call_args.kwargs["native"][3], ["--project=" + parent, *args[1:]])
                chat(parent, "Unrelated")
                self.assertIsNone(desktop_default(binding, root))
                cid = chat(parent, args[2])
                self.assertEqual(desktop_default(binding, root), (parent, cid))
                Sessions.native(sessions, "antigravity", "new", str(workspace), parent, "Second", str(uuid4()))
                second = sessions.start.call_args.kwargs["native"][3]
                self.assertEqual(second[:2], ["--project=" + parent, "--prompt-interactive"])
                self.assertNotIn(binding["BindingId"], second[2])
                chat(parent, args[2])
                self.assertIsNone(desktop_default(binding, root))


if __name__ == "__main__":
    unittest.main()
