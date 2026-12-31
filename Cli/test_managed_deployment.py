"""Inert fixtures: no Gateway, launcher, world tool or game starts."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import managed_deployment as managed
from magnetar_config import CONCEALMENT_ID
from test_packaged_plugins import PackagedPluginsTest


def fake_magnetar(dll: Path, version: tuple[int, int, int, int]) -> None:
    """A stand-in MagnetarInterim.dll: just the VS_FIXEDFILEINFO head of a version resource."""
    major, minor, build, revision = version
    dll.parent.mkdir(parents=True, exist_ok=True)
    dll.write_bytes(b"MZ fixture" + bytes(6) + (0xFEEF04BD).to_bytes(4, "little") + (0x10000).to_bytes(4, "little")
                    + ((major << 16) | minor).to_bytes(4, "little") + ((build << 16) | revision).to_bytes(4, "little"))


class ManagedPreparationTest(unittest.TestCase):
    def test_conversion_logs_beside_the_world_not_in_tmpdir(self):
        # SE-2302: MagnetarWorld's game log defaults to TMPDIR, which is tmpfs on a region host.
        with tempfile.TemporaryDirectory() as directory:
            base = Path(directory)
            source = base / "source"
            source.mkdir()
            (source / "Sandbox.sbc").write_text("<MyObjectBuilder_Checkpoint />")
            seen = {}

            def run(command, check, env):
                seen.update(env)
                output = Path(command[-1])
                output.mkdir(parents=True)
                (output / "Sandbox.sbc").write_text("<MyObjectBuilder_Checkpoint />")

            with patch.object(managed, "installation"), patch.object(managed.subprocess, "run", run):
                managed.convert(base / "root", source, base / "converted" / "world")
            self.assertEqual(str(base / "converted" / "world.world-tool.log"), seen["MAGNETAR_WORLD_LOG"])

    def test_cli_import_does_not_modify_verified_package(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for filename in ("managed_deployment.py", "magnetar_config.py"):
                shutil.copyfile(Path(__file__).parent / filename, root / filename)
            before = managed.inventory(root)
            subprocess.run([sys.executable, "-E", str(root / "managed_deployment.py"), "--help"],
                           check=True, capture_output=True)
            self.assertEqual(before, managed.inventory(root))

    def test_profile_patch_keeps_namespaces_named_in_attribute_values(self):
        # #1371: MES stores object-typed ScriptManager variables (xsi:type="xsd:string"). XmlSerializer resolves
        # that prefix, so a patched checkpoint without the root's xmlns:xsd no longer loads.
        with tempfile.TemporaryDirectory() as temporary:
            world = Path(temporary)
            for filename in ("Sandbox.sbc", "Sandbox_config.sbc"):
                (world / filename).write_text(
                    '<?xml version="1.0" encoding="utf-8"?>\n<MyObjectBuilder_Checkpoint '
                    'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
                    '  <SessionName>Old</SessionName>\n  <ScriptManagerData><variables><dictionary><item>'
                    '<Key>MES-SavedDataId</Key><Value xsi:type="xsd:string">1</Value></item></dictionary></variables>'
                    '</ScriptManagerData>\n  <Settings><MaxPlayers>4</MaxPlayers></Settings>\n  <Mods />\n'
                    '</MyObjectBuilder_Checkpoint>\n', encoding="utf-8")
            managed.apply_profile_patch(world, "<MyObjectBuilder_Checkpoint><SessionName>New</SessionName><Settings>"
                                               "<MaxPlayers>200</MaxPlayers></Settings><Mods /></MyObjectBuilder_Checkpoint>")
            for filename in ("Sandbox.sbc", "Sandbox_config.sbc"):
                path = world / filename
                text = path.read_text(encoding="utf-8")
                declared = {prefix for _, (prefix, _) in ET.iterparse(path, events=("start-ns",))}
                named = {value.split(":")[0] for element in ET.parse(path).iter() for key, value in element.attrib.items()
                         if key == "{http://www.w3.org/2001/XMLSchema-instance}type" and ":" in value}
                self.assertEqual({"xsd"}, named)
                self.assertLessEqual(named | {"xsi"}, declared, filename)
                self.assertEqual(1, text.count("xmlns:xsd="))
                self.assertTrue(text.startswith("<?xml version='1.0' encoding='utf-8'?>\n<MyObjectBuilder_Checkpoint"))
                root = ET.parse(path).getroot()
                self.assertEqual("New", root.findtext("SessionName"))
                self.assertEqual("200", root.findtext("Settings/MaxPlayers"))

    def test_game_mode_tag_follows_vanilla(self):
        def tag(settings):
            return managed.game_mode_tag(ET.ElementTree(ET.fromstring(
                f"<MyObjectBuilder_Checkpoint><Settings>{settings}</Settings></MyObjectBuilder_Checkpoint>")))
        self.assertEqual("C", tag("<InventorySizeMultiplier>10</InventorySizeMultiplier>"))
        self.assertEqual("C", tag("<GameMode>Creative</GameMode>"))
        self.assertEqual("S3-1-3-3", tag("<GameMode>Survival</GameMode>"))
        self.assertEqual("S10-3-1-3", tag("<GameMode>Survival</GameMode><InventorySizeMultiplier>10.9</InventorySizeMultiplier>"
                                          "<BlocksInventorySizeMultiplier>3</BlocksInventorySizeMultiplier>"
                                          "<AssemblerSpeedMultiplier>1</AssemblerSpeedMultiplier>"))

    def test_multiple_configuration_types_and_ambiguous_inputs(self):
        first = {"configType": "Example.FirstConfig", "configuration": {"Value": 1}}
        second = {"configType": "Example.SecondConfig", "configuration": {"Value": 2}}
        self.assertEqual(first, managed.plugin_configuration(first))
        multi = {"configurations": [first, second]}
        self.assertEqual(multi, managed.plugin_configuration(multi))
        for invalid in ({"configurations": [first, first]}, {**first, **multi},
                        {"configType": "Example.Missing"}, {"configurations": "invalid"},
                        {"configType": "", "configuration": {}}, {"unexpected": True}):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                managed.plugin_configuration(invalid)

    def test_log_retention_needs_magnetar_2_4_3_11(self):
        with tempfile.TemporaryDirectory() as temporary:
            launcher = Path(temporary) / "MagnetarInterim.bin"
            self.assertEqual([], managed.magnetar_config.log_retention_args(launcher, None))  # no Magnetar build found
            fake_magnetar(launcher.with_suffix(".dll"), (2, 4, 3, 10))
            self.assertEqual((2, 4, 3, 10), managed.magnetar_config.magnetar_version(launcher))
            self.assertEqual([], managed.magnetar_config.log_retention_args(launcher, None))
            with self.assertRaisesRegex(ValueError, "2.4.3.11"):
                managed.magnetar_config.log_retention_args(launcher, {"maxAgeDays": 14, "maxSizeMB": 1024})

    def test_node_havok_workers(self):
        def config(mode):
            return {
                "configType": "ServerPlugin.Config.PerformanceConfig",
                "configuration": {
                    "values": {"havokThreadCountMode": mode, "havokThreadCount": 15}
                },
            }

        def workers(values):
            settings = values["configuration"]["values"]
            return settings["havokThreadCountMode"], settings["havokThreadCount"]

        auto = config("Auto")
        auto["configuration"]["values"]["pinHavokThreads"] = False
        resolved = managed.node_havok(auto)
        self.assertEqual(("Manual", 4), workers(resolved))
        self.assertIs(resolved["configuration"]["values"]["pinHavokThreads"], False)
        self.assertEqual(("Auto", 15), workers(auto))
        for mode in ("Manual", "Game"):
            self.assertEqual((mode, 15), workers(managed.node_havok(config(mode))))
        multi = managed.node_havok({"configurations": [config("Auto")]})
        self.assertEqual(("Manual", 4), workers(multi["configurations"][0]))
        self.assertEqual({}, managed.node_havok({}))

    def test_per_host_manifests_replay_and_tamper_rejection(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            root = base / "installation"
            package = root / "Package"
            payload = root / "Dependencies/payload"
            for folder, plugin in ((package / "plugins/ClusterNode", "cluster-node"),
                (package / "plugins/WorldAuthority", "cluster-wa"),
                (package / "plugins/Concealment", CONCEALMENT_ID),
                (payload / "DirectTransport", "direct-transport"),
                (payload / "CommonPlugins/Dotnet", "dotnet-compat"),
                (payload / "CommonPlugins/Linux", "linux-compat"),
                (payload / "CommonPlugins/Performance", managed.PERFORMANCE_ID)):
                PackagedPluginsTest.bundle(folder, plugin)
            # SE-1078: the bundled Concealment is not a profile plugin; its packaged default is canonical.
            concealment_default = {"configType": "Shared.Config.PluginConfig",
                "configuration": {"schema": {}, "defaults": {"Enabled": True}, "values": {"Enabled": True}}}
            managed.write_json(package / "plugins/Concealment/canonical-configuration.json", concealment_default)
            (payload / "DirectTransport/LiteNetLib.dll").write_bytes(b"fixture")
            fake_magnetar(payload / "Magnetar/MagnetarInterim.dll", (2, 4, 3, 11))
            ds = payload / "DedicatedServer/DedicatedServer64"
            ds.mkdir(parents=True)
            for file in ("Sandbox.Common.dll", "Sandbox.Game.dll", "SpaceEngineers.Game.dll",
                "SpaceEngineers.ObjectBuilders.dll", "VRage.dll", "VRage.Game.dll", "VRage.Library.dll"):
                (ds / file).write_bytes(b"fixture")
            files = {name: {"sha256": sha} for name, sha in managed.inventory(root).items()}
            managed.write_json(root / "inputs.json", {"clusterId": "test", "files": files})
            renamed = base / managed.digest(root / "inputs.json")
            root.rename(renamed)
            root = renamed
            # Quasar's Host links installation files read-only from its content store.
            for path in root.rglob("*"):
                if path.is_file():
                    path.chmod(0o444)
            world = base / "world"
            world.mkdir()
            (world / "Sandbox.sbc").write_text("<MyObjectBuilder_Checkpoint><Settings><GameMode>Survival</GameMode>"
                "<InventorySizeMultiplier>10</InventorySizeMultiplier><BlocksInventorySizeMultiplier>3</BlocksInventorySizeMultiplier>"
                "<AssemblerSpeedMultiplier>3</AssemblerSpeedMultiplier><RefinerySpeedMultiplier>3.5</RefinerySpeedMultiplier>"
                "<SyncDistance>3000</SyncDistance></Settings></MyObjectBuilder_Checkpoint>")
            # SE-2946: the split writes the seed of the new cluster's units registry beside the world.
            (world / "units-seed").mkdir()
            (world / "units-seed/units.jsonl").write_text("")
            spec = {"schemaVersion": 1, "clusterId": "test", "worldId": "world-1", "serverName": "Test",
                "worldName": "Test World", "messageOfTheDay": "Welcome to %worldname%",
                "binaryVersion": "fixture", "memberLimit": 16, "administrators": ["76561199500000001", 76561199500000002],
                "hosts": [{"id": host, "runRoot": str(base / (host + "-run")),
                    "executorTokenEnvironmentVariable": "EXECUTOR_TOKEN"} for host in ("host-1", "host-2")],
                "gatewayHost": "host-1", "gatewayControl": "127.0.0.1:29416", "steamListen": "0.0.0.0:27016",
                "internalNetworks": ["127.0.0.0/8"], "joinTokenEnvironmentVariable": "JOIN_TOKEN",
                "adminTokenEnvironmentVariable": "ADMIN_TOKEN", "adminTokensFileEnvironmentVariable": "ADMIN_TOKENS_FILE",
                "worldFiles": managed.inventory(world), "nodes": [
                    {"slotKey": "node-1", "nodeId": "node-1", "host": "host-1", "role": "regular",
                     "catalogSlot": 1, "backend": "127.0.0.1:28417", "control": "127.0.0.1:29417"},
                    {"slotKey": "wa-1", "nodeId": "wa-1", "host": "host-2", "role": "WA",
                     "catalogSlot": 2, "backend": "127.0.0.1:28418", "control": "127.0.0.1:29418"}],
                "pluginConfigurations": {managed.PERFORMANCE_ID: {
                    "configType": "ServerPlugin.Config.PerformanceConfig",
                    "configuration": {"values": {"havokThreadCountMode": "Auto", "havokThreadCount": 15}}}}}
            spec_path = base / "spec.json"
            managed.write_json(spec_path, spec)
            sha = managed.digest(spec_path)
            with patch.dict("os.environ", {"CLUSTER_HUB_PLUGINS": ""}), \
                 patch.object(managed.subprocess, "run") as check:
                check.return_value.returncode = 0

                def run(command, *args, **kwargs):
                    if "--fresh" in command:
                        registry = Path(command[command.index("--fresh") + 1])
                        registry.mkdir(parents=True)
                        (registry / "registry.db").write_text("units")
                    return check.return_value

                check.side_effect = run
                results = [managed.prepare(root, spec_path, sha, host, world, base / (host + "-config"))
                           for host in ("host-1", "host-2")]
                self.assertIn("--check-plugin-sdk", check.call_args_list[0].args[0])
                # SE-2946: the Gateway host's bundle seeds the runtime's registry, made from the world's units-seed/.
                fresh = [call.args[0] for call in check.call_args_list if "--fresh" in call.args[0]]
                self.assertEqual(1, len(fresh))
                self.assertEqual(["--convert-units", "apply", "--fresh"], fresh[0][2:5])
                self.assertTrue(fresh[0][-1].endswith("seed/world/units-seed"))
                seeded = [managed.read_json(Path(result["manifest"]))["initialDirectories"] for result in results]
                self.assertEqual("seed/registry", seeded[0]["gateway/registry"])
                self.assertNotIn("gateway/registry", seeded[1])
                self.assertTrue((Path(results[0]["manifest"]).parent / "seed/registry/registry.db").is_file())
                self.assertEqual(results[0]["revision"], results[1]["revision"])
                roles = set()
                for host, result in zip(("host-1", "host-2"), results):
                    manifest = Path(result["manifest"])
                    bundle = managed.read_json(manifest)
                    self.assertEqual(1, len(bundle["nodes"]))
                    self.assertEqual(host == "host-1", bundle["gateway"] is not None)
                    if bundle["gateway"] is not None:
                        # the browser row shows the world's own multipliers and sync distance (#1529)
                        admission = managed.read_json(manifest.parent / "admission.json")
                        self.assertEqual(("S10-3-3-3", 3000, 0, []), (admission["gameMode"], admission["syncDistance"],
                                                                     admission["modCount"], admission["modIds"]))
                        self.assertEqual("Test World", admission["worldName"])
                        # SE-796: the Gateway hashes this world's settings at its start for node admission
                        self.assertEqual(str(base / "host-1-run/world"), bundle["gateway"]["environment"]["CLUSTER_WORLD"])
                    self.assertFalse((base / (host + "-run")).exists())
                    self.assertIn("-noupdate", bundle["nodes"][0]["arguments"])
                    # SE-2727: the Host's ready deadline outlasts the start plus the catch-up wait the node is given.
                    node = bundle["nodes"][0]
                    catchup = int(node["environment"]["CLUSTER_VOXEL_CATCHUP_MAX_SECONDS"])
                    roles.add(node["role"])
                    if node["role"] == "WorldAuthority":
                        # The World Authority does not wait for a catch-up and keeps the old deadline.
                        self.assertEqual(managed.NODE_START_SECONDS, node["readyTimeoutSeconds"])
                    else:
                        self.assertGreaterEqual(node["readyTimeoutSeconds"], catchup + managed.NODE_START_SECONDS)
                        self.assertLessEqual(node["readyTimeoutSeconds"], 1800)
                    # Vanilla reads Administrators as [XmlArrayItem("unsignedLong")] and skips any other item (#1212).
                    cfg = ET.parse(manifest.parent / f"seed/{bundle['nodes'][0]['slotKey']}/SpaceEngineers-Dedicated.cfg")
                    self.assertEqual([("unsignedLong", "76561199500000001"), ("unsignedLong", "76561199500000002")],
                                     [(item.tag, item.text) for item in cfg.getroot().find("Administrators")])
                    # The players' world name and MOTD; worldId stays the identity (SE-755).
                    self.assertEqual(("Test World", "Welcome to %worldname%", None), (cfg.findtext("WorldName"),
                        cfg.findtext("MessageOfTheDay"), cfg.find("MessageOfTheDayUrl")))
                    # Quasar seeds mod configs into Saves/<worldId>: the save folder must not follow the name (SE-788).
                    self.assertEqual("world-1", bundle["nodes"][0]["environment"]["CLUSTER_SAVE_FOLDER"])
                    # SE-2874: the configuration seed links the installation's read-only plugin files. Its manifests
                    # name the seed's own paths, so they are new files.
                    local = manifest.parent / f"config/{node['slotKey']}/Local"
                    installed = root / "Dependencies/payload/CommonPlugins/Linux"
                    self.assertTrue((local / "Linux/Linux.dll").samefile(installed / "Linux.dll"))
                    self.assertFalse((local / "Linux/Linux.xml").samefile(installed / "Linux.xml"))
                    self.assertEqual(result, managed.prepare(root, spec_path, sha, host, world, manifest.parent))
                self.assertEqual({"WorldAuthority", "Regular"}, roles)
                shared_spec = json.loads(json.dumps(spec))
                for slot, host in [(5, "host-1"), (3, "host-2")]:
                    shared_spec["nodes"].insert(
                        0,
                        {
                            "slotKey": f"node-{slot}",
                            "nodeId": f"node-{slot}",
                            "host": host,
                            "role": "regular",
                            "catalogSlot": slot,
                            "backend": f"127.0.0.1:{28416 + slot}",
                            "control": f"127.0.0.1:{29416 + slot}",
                        },
                    )
                shared_path = base / "shared-spec.json"
                managed.write_json(shared_path, shared_spec)
                shared_sha = managed.digest(shared_path)
                for host in ("host-1", "host-2"):
                    result = managed.prepare(
                        root,
                        shared_path,
                        shared_sha,
                        host,
                        world,
                        base / (host + "-shared-config"),
                    )
                    bundle = managed.read_json(Path(result["manifest"]))
                    indices = {
                        n["nodeId"]: n["environment"].get("CLUSTER_NODE_LOCAL_INDEX")
                        for n in bundle["nodes"]
                    }
                    expected = (
                        {"node-1": "0", "node-5": "1"}
                        if host == "host-1"
                        else {"wa-1": None, "node-3": "0"}
                    )
                    self.assertEqual(expected, indices)
                    for node in bundle["nodes"]:
                        canonical = managed.read_json(
                            Path(result["manifest"]).parent
                            / node["configurationSeed"]
                            / "canonical.json"
                        )
                        performance = next(
                            p
                            for p in canonical["plugins"]
                            if p["id"] == managed.PERFORMANCE_ID
                        )
                        concealment = next(
                            p for p in canonical["plugins"] if p["id"] == CONCEALMENT_ID
                        )
                        self.assertEqual(
                            concealment_default,
                            {
                                k: concealment[k]
                                for k in ("configType", "configuration")
                            },
                        )
                        settings = performance["configuration"]["values"]
                        self.assertEqual(
                            ("Manual", 4),
                            (
                                settings["havokThreadCountMode"],
                                settings["havokThreadCount"],
                            ),
                        )
                # SE-2205: a two-region layout as Quasar writes it (SE-2198): the Gateway runs its main relay as
                # gateway-rs beside it, the region host runs its region's relay over TCP to the Registry.
                region_spec = json.loads(json.dumps(spec))
                region_spec["directListen"] = "127.0.0.1:27116"
                region_spec["hosts"][0]["region"], region_spec["hosts"][1]["region"] = "eu", "us"
                region_spec["regions"] = {"eu": {"reserve": 4}, "us": {"reserve": 2, "displayName": "US East"}}
                region_spec["gateways"] = [
                    {"host": "host-1", "region": "eu", "steam": "0.0.0.0:27016", "direct": "127.0.0.1:27116",
                     "serverName": "Test"},
                    {"host": "host-2", "region": "us", "steam": "0.0.0.0:28000", "direct": "127.0.0.2:27116",
                     "ipcListen": "127.0.0.1:29616", "serverName": "Test US East"}]
                region_spec["regionLink"] = {"rttMs": 250, "mtu": 1380, "holdSeconds": 120}
                region_spec["regionNotice"] = {"delaySeconds": 5, "repeatSeconds": 60, "pausedText": "Paused.", "resumedText": "Running."}
                region_path = base / "region-spec.json"
                managed.write_json(region_path, region_spec)
                region_sha = managed.digest(region_path)
                gateway_bundle, region_bundle = (managed.read_json(Path(managed.prepare(
                    root, region_path, region_sha, host, world, base / (host + "-region-config"))["manifest"]))
                    for host in ("host-1", "host-2"))
                socket = "../gateway-relay.sock"  # <runRoot>/gateway-relay.sock from <runRoot>/gateway and /relay
                arguments = gateway_bundle["gateway"]["arguments"]
                self.assertEqual(["--relay", "external", "--relay-socket", socket, "--region", "eu",
                                  "--region-relays", str(base / "host-1-region-config/region-relays.json")],
                                 arguments[arguments.index("--relay"):arguments.index("--relay") + 8])
                self.assertEqual([29416, 29616], gateway_bundle["gateway"]["reservedPorts"])
                self.assertEqual({"executable": "Package/gateway-rs/gateway-rs", "workingDirectory": "{runRoot}",
                                  "arguments": ["--socket", socket], "environment": {},
                                  "reservedPorts": [27016, 27116]}, gateway_bundle["relay"])
                self.assertEqual({"executable": "Package/gateway-rs/gateway-rs", "workingDirectory": "{runRoot}",
                                  "arguments": ["--ipc", "tcp://127.0.0.1:29616", "--gateway-id", "host-2",
                                                "--region", "us", "--ipc-dead-seconds", "10.0"],
                                  "environment": {}, "secretEnvironment": {"CLUSTER_RELAY_TOKEN": "JOIN_TOKEN"},
                                  "reservedPorts": [28000, 27116]}, region_bundle["relay"])
                self.assertIsNone(region_bundle["gateway"])
                self.assertNotIn("storage", gateway_bundle)
                # SE-2104: the Steam login token goes to the process that runs the main GameServer only: gateway-rs with
                # the external relay, the Gateway with the in-process one, never a region relay. By reference only.
                self.assertNotIn("secretEnvironment", gateway_bundle["relay"])
                self.assertEqual(1, managed.read_json(
                    Path(managed.__file__).with_name("deployment-capabilities.json"))["steamLoginToken"])
                token_spec = json.loads(json.dumps(region_spec))
                token_spec["steamLoginTokenEnvironmentVariable"] = "STEAM_GSLT"
                managed.write_json(base / "token-spec.json", token_spec)
                token_sha = managed.digest(base / "token-spec.json")
                main_bundle, far_bundle = (managed.read_json(Path(managed.prepare(
                    root, base / "token-spec.json", token_sha, host, world, base / (host + "-token-config"))["manifest"]))
                    for host in ("host-1", "host-2"))
                self.assertEqual({"CLUSTER_STEAM_LOGIN_TOKEN": "STEAM_GSLT"}, main_bundle["relay"]["secretEnvironment"])
                self.assertNotIn("CLUSTER_STEAM_LOGIN_TOKEN", main_bundle["gateway"]["secretEnvironment"])
                self.assertEqual({"CLUSTER_RELAY_TOKEN": "JOIN_TOKEN"}, far_bundle["relay"]["secretEnvironment"])
                for token_bundle in (main_bundle, far_bundle):
                    self.assertTrue(all("CLUSTER_STEAM_LOGIN_TOKEN" not in n.get("secretEnvironment", {})
                                        and "CLUSTER_STEAM_LOGIN_TOKEN" not in n["environment"]
                                        for n in token_bundle["nodes"]))
                inprocess_spec = json.loads(json.dumps(spec))
                inprocess_spec["gatewayRelay"] = "internal"
                inprocess_spec["steamLoginTokenEnvironmentVariable"] = "STEAM_GSLT"
                managed.write_json(base / "inprocess-token-spec.json", inprocess_spec)
                inprocess = managed.read_json(Path(managed.prepare(
                    root, base / "inprocess-token-spec.json", managed.digest(base / "inprocess-token-spec.json"),
                    "host-1", world, base / "inprocess-token-config")["manifest"]))
                self.assertNotIn("relay", inprocess)
                self.assertEqual("STEAM_GSLT", inprocess["gateway"]["secretEnvironment"]["CLUSTER_STEAM_LOGIN_TOKEN"])
                for name, bad in (("bad-name", "not a variable"), ("bad-type", 5)):
                    bad_spec = json.loads(json.dumps(spec))
                    bad_spec["steamLoginTokenEnvironmentVariable"] = bad
                    managed.write_json(base / f"{name}.json", bad_spec)
                    with self.subTest(bad=bad), self.assertRaises(ValueError):
                        managed.prepare(root, base / f"{name}.json", managed.digest(base / f"{name}.json"), "host-1",
                                        world, base / f"{name}-config")
                # SE-2282: with storageListen the Gateway host runs the storage service on its shared directory and
                # every node is pointed at it; the region host gets no directory of its own.
                storage_spec = json.loads(json.dumps(region_spec))
                storage_spec["storageListen"] = "127.0.0.1:27316"
                managed.write_json(base / "storage-spec.json", storage_spec)
                storage_sha = managed.digest(base / "storage-spec.json")
                main_bundle, far_bundle = (managed.read_json(Path(managed.prepare(
                    root, base / "storage-spec.json", storage_sha, host, world, base / (host + "-storage-config"))["manifest"]))
                    for host in ("host-1", "host-2"))
                shared_root = main_bundle["runtimeRoot"] + "/plugin-shared"
                self.assertEqual({"executable": "Package/gateway-rs/cluster-storage", "workingDirectory": "{runRoot}",
                                  "arguments": ["serve", "--root", shared_root, "--listen", "127.0.0.1:27316",
                                                "--registry", "http://" + storage_spec["gatewayControl"],
                                                *(part for network in storage_spec["internalNetworks"] for part in ("--allow", network))],
                                  "environment": {}, "secretEnvironment": {"CLUSTER_STORAGE_TOKEN": "JOIN_TOKEN"},
                                  "reservedPorts": [27316]}, main_bundle["storage"])
                self.assertNotIn("storage", far_bundle)
                self.assertTrue(main_bundle["nodes"] and far_bundle["nodes"])
                for node in main_bundle["nodes"]:
                    self.assertEqual(("tcp://127.0.0.1:27316", shared_root),
                                     (node["environment"]["CLUSTER_STORAGE"], node["environment"]["CLUSTER_SHARED_ROOT"]))
                for node in far_bundle["nodes"]:
                    self.assertEqual("tcp://127.0.0.1:27316", node["environment"]["CLUSTER_STORAGE"])
                    self.assertNotIn("CLUSTER_SHARED_ROOT", node["environment"])
                storage_spec["storageListen"] = "0.0.0.0:27316"
                managed.write_json(base / "storage-any.json", storage_spec)
                with self.assertRaisesRegex(ValueError, "storageListen"):
                    managed.prepare(root, base / "storage-any.json", managed.digest(base / "storage-any.json"), "host-1", world, base / "storage-any-config")
                relays_file = managed.read_json(base / "host-1-region-config/region-relays.json")
                self.assertEqual({"eu": "eu", "us": "us"}.items(), {
                    "eu": relays_file["hostRegions"]["host-1"], "us": relays_file["hostRegions"]["host-2"]}.items())
                self.assertEqual(region_spec["regions"], relays_file["regions"])
                self.assertEqual({"rttMs": 250}, relays_file["regionLink"])  # SE-2199
                self.assertEqual(region_spec["regionNotice"], relays_file["regionNotice"])
                self.assertEqual([{"id": "host-2", "region": "us", "ipcListen": "127.0.0.1:29616",
                                   "steam": "0.0.0.0:28000", "direct": "127.0.0.2:27116",
                                   "serverName": "Test US East", "holdSeconds": 120, "deadSeconds": 10.0,
                                   "linkMtu": 1380}],
                                 relays_file["relays"])
                # SE-2220: every node caps its node links at the path MTU when it is small (LinkMtu.Cap).
                self.assertEqual({"1380"}, {node["environment"].get("CLUSTER_LINK_MTU")
                                            for bundle in (gateway_bundle, region_bundle) for node in bundle["nodes"]})
                self.assertNotIn("CLUSTER_LINK_MTU", bundle["nodes"][0]["environment"])
                # Quasar (CometWorks/quasar#500) always writes regionLink.mtu, 0 for the default: no cap, as before.
                default_spec = json.loads(json.dumps(region_spec))
                default_spec["regionLink"]["mtu"] = 0
                default_path = base / "default-mtu-spec.json"
                managed.write_json(default_path, default_spec)
                default_bundle = managed.read_json(Path(managed.prepare(
                    root, default_path, managed.digest(default_path), "host-1", world,
                    base / "default-mtu-config")["manifest"]))
                self.assertEqual([0], [r["linkMtu"] for r in managed.read_json(
                    base / "default-mtu-config/region-relays.json")["relays"]])
                self.assertFalse(any("CLUSTER_LINK_MTU" in node["environment"] for node in default_bundle["nodes"]))
                # SE-2684: without regions the Gateway also runs its main relay as gateway-rs, the only relay with the
                # Network Stabilizer (SE-2677). gatewayRelay or CLUSTER_RELAY "internal" keeps it in the Gateway.
                single = managed.read_json(Path(results[0]["manifest"]))
                arguments = single["gateway"]["arguments"]
                self.assertEqual(["--relay", "external", "--relay-socket", socket],
                                 arguments[arguments.index("--relay"):arguments.index("--relay") + 4])
                self.assertNotIn("--region", arguments)
                self.assertEqual([29416], single["gateway"]["reservedPorts"])
                self.assertEqual({"executable": "Package/gateway-rs/gateway-rs", "workingDirectory": "{runRoot}",
                                  "arguments": ["--socket", socket], "environment": {},
                                  "reservedPorts": [27016]}, single["relay"])
                self.assertNotIn("relay", managed.read_json(Path(results[1]["manifest"])))
                internal_spec = json.loads(json.dumps(spec))
                internal_spec["gatewayRelay"] = "internal"
                internal_path = base / "internal-spec.json"
                managed.write_json(internal_path, internal_spec)
                with patch.dict(managed.os.environ, {"CLUSTER_RELAY": "external"}):  # the spec field wins
                    internal = managed.read_json(Path(managed.prepare(root, internal_path, managed.digest(internal_path),
                        "host-1", world, base / "internal-config")["manifest"]))
                with patch.dict(managed.os.environ, {"CLUSTER_RELAY": "internal"}):
                    from_env = managed.read_json(Path(managed.prepare(root, spec_path, managed.digest(spec_path),
                        "host-1", world, base / "internal-env-config")["manifest"]))
                for bundle in (internal, from_env):
                    self.assertNotIn("relay", bundle)
                    self.assertNotIn("--relay", bundle["gateway"]["arguments"])
                    self.assertEqual([29416, 27016], bundle["gateway"]["reservedPorts"])
                for value, error in (("inprocess", "gatewayRelay must be external or internal"),
                                     ("internal", "region relays need gatewayRelay external")):
                    refused = json.loads(json.dumps(region_spec if value == "internal" else spec))
                    refused["gatewayRelay"] = value
                    refused_path = base / f"refused-{value}.json"
                    managed.write_json(refused_path, refused)
                    with self.assertRaisesRegex(ValueError, error):
                        managed.prepare(root, refused_path, managed.digest(refused_path), "host-1", world,
                                        base / f"refused-{value}-config")
                bad = json.loads(json.dumps(region_spec))
                bad["gateways"][1]["ipcListen"] = "127.0.0.1:29416"
                region_path.write_text(json.dumps(bad))
                with self.assertRaisesRegex(ValueError, "ipcListen port 29416 collides"):
                    managed.prepare(root, region_path, managed.digest(region_path), "host-1", world,
                                    base / "bad-region-config")
                bad["gateways"][1]["ipcListen"] = "127.0.0.1:29616"
                bad["regionNotice"] = {"delay": 5}
                region_path.write_text(json.dumps(bad))
                with self.assertRaisesRegex(ValueError, "regionNotice takes only"):
                    managed.prepare(root, region_path, managed.digest(region_path), "host-1", world,
                                    base / "bad-region-config")
                del bad["regionNotice"]
                bad["hosts"][1]["region"] = "mars"
                region_path.write_text(json.dumps(bad))
                with self.assertRaisesRegex(ValueError, "host host-2 is in no known region"):
                    managed.prepare(root, region_path, managed.digest(region_path), "host-1", world,
                                    base / "bad-region-config")
                # SE-2199: the production shape. Cluster addresses and internalNetworks on the VPN subnet only, the
                # Steam binds public (or 0.0.0.0) outside it, no Direct frontend: prepared as is, with the Steam
                # binds where the relays take them and CLUSTER_INTERNAL_NETWORKS left the VPN subnet.
                vpn_spec = json.loads(json.dumps(region_spec))
                del vpn_spec["directListen"]
                vpn_spec["internalNetworks"] = ["10.99.0.0/24"]
                vpn_spec["gatewayControl"] = "10.99.0.1:29416"
                vpn_spec["steamListen"] = "203.0.113.10:27016"
                for node, address in zip(vpn_spec["nodes"], ("10.99.0.1", "10.99.0.2")):
                    node["backend"] = address + ":" + node["backend"].rsplit(":", 1)[1]
                    node["control"] = address + ":" + node["control"].rsplit(":", 1)[1]
                for entry, steam in zip(vpn_spec["gateways"], ("203.0.113.10:27016", "0.0.0.0:27016")):
                    entry["steam"] = steam
                    del entry["direct"]
                vpn_spec["gateways"][1]["ipcListen"] = "10.99.0.1:29616"
                vpn_path = base / "vpn-spec.json"
                managed.write_json(vpn_path, vpn_spec)
                vpn_gateway, vpn_region = (managed.read_json(Path(managed.prepare(
                    root, vpn_path, managed.digest(vpn_path), host, world, base / (host + "-vpn-config"))["manifest"]))
                    for host in ("host-1", "host-2"))
                arguments = vpn_gateway["gateway"]["arguments"]
                environment = vpn_gateway["gateway"]["environment"]
                self.assertEqual(["--steam", "203.0.113.10:27016"], arguments[:2])
                self.assertNotIn("--direct", arguments)
                self.assertEqual(("10.99.0.0/24", "false", "false"), (environment["CLUSTER_INTERNAL_NETWORKS"],
                                 environment["CLUSTER_DIRECT"], environment["CLUSTER_ALLOW_TEST_ACCEPT_ALL"]))
                self.assertEqual([27016], vpn_gateway["relay"]["reservedPorts"])
                self.assertEqual([27016], vpn_region["relay"]["reservedPorts"])
                self.assertEqual([("10.99.0.1:29616", "0.0.0.0:27016", None)], [(r["ipcListen"], r["steam"], r["direct"])
                                 for r in managed.read_json(base / "host-1-vpn-config/region-relays.json")["relays"]])
                self.assertEqual(1, managed.read_json(
                    Path(managed.__file__).with_name("deployment-capabilities.json"))["regions"])
                # SE-2155: a second World Authority slot is the warm standby; both start parked and the first to
                # ask is promoted. A single World Authority starts as before, and a third one is refused.
                self.assertNotIn("CLUSTER_WA_STANDBY", managed.read_json(Path(results[1]["manifest"]))["nodes"][0]["environment"])
                standby_spec = json.loads(json.dumps(spec))
                standby_spec["nodes"].append({"slotKey": "wa-2", "nodeId": "wa-2", "host": "host-2", "role": "WA",
                    "catalogSlot": 3, "backend": "127.0.0.1:28419", "control": "127.0.0.1:29419"})
                standby_path = base / "standby-spec.json"
                managed.write_json(standby_path, standby_spec)
                for host in ("host-1", "host-2"):
                    result = managed.prepare(root, standby_path, managed.digest(standby_path), host, world,
                                             base / (host + "-standby-config"))
                    nodes = managed.read_json(Path(result["manifest"]))["nodes"]
                    self.assertEqual({node["slotKey"]: node["role"] == "WorldAuthority" for node in nodes},
                                     {node["slotKey"]: node["environment"].get("CLUSTER_WA_STANDBY") == "1" for node in nodes})
                    if host == "host-1":
                        gateway_slots = managed.read_json(Path(result["manifest"]).parent / "managed.json")["slots"]
                        self.assertEqual(["wa-1", "wa-2"], [slot["slotKey"] for slot in gateway_slots if slot["role"] == "WA"])
                standby_spec["nodes"].append({"slotKey": "wa-3", "nodeId": "wa-3", "host": "host-2", "role": "WA",
                    "catalogSlot": 4, "backend": "127.0.0.1:28420", "control": "127.0.0.1:29420"})
                standby_path.write_text(json.dumps(standby_spec))
                with self.assertRaisesRegex(ValueError, "one World Authority, or two"):
                    managed.prepare(root, standby_path, managed.digest(standby_path), "host-1", world,
                                    base / "three-authorities")
                modded_world = base / "modded-world"
                shutil.copytree(world, modded_world)
                (modded_world / "Sandbox.sbc").write_text(
                    "<MyObjectBuilder_Checkpoint><Settings><SyncDistance>3000</SyncDistance></Settings>"
                    "<Mods><ModItem><PublishedFileId>123456789</PublishedFileId></ModItem></Mods>"
                    "</MyObjectBuilder_Checkpoint>")
                modded_spec = json.loads(json.dumps(spec))
                modded_spec["worldFiles"] = managed.inventory(modded_world)
                modded_path = base / "modded-spec.json"
                managed.write_json(modded_path, modded_spec)
                with self.assertRaisesRegex(ValueError, "verified local payload"):
                    managed.prepare(root, modded_path, managed.digest(modded_path), "host-1",
                                    modded_world, base / "modded-config")
                self.assertFalse((base / "modded-config").exists())
                (modded_world / "Sandbox.sbc").write_bytes((world / "Sandbox.sbc").read_bytes())
                (modded_world / "Sandbox_config.sbc").write_text(
                    "<MyObjectBuilder_WorldConfiguration><Mods><ModItem /></Mods></MyObjectBuilder_WorldConfiguration>")
                modded_spec["worldFiles"] = managed.inventory(modded_world)
                modded_path.write_text(json.dumps(modded_spec))
                with self.assertRaisesRegex(ValueError, "verified local payload"):
                    managed.prepare(root, modded_path, managed.digest(modded_path), "host-1",
                                    modded_world, base / "modded-config")
                mod_item = ("<ModItem><Name>123456789.sbm</Name><PublishedFileId>123456789</PublishedFileId>"
                            "</ModItem>")
                checkpoint = ("<MyObjectBuilder_Checkpoint><Settings><SyncDistance>3000</SyncDistance>"
                              f"</Settings><Mods>{mod_item}</Mods></MyObjectBuilder_Checkpoint>")
                (modded_world / "Sandbox.sbc").write_text(checkpoint)
                (modded_world / "Sandbox_config.sbc").write_text(
                    f"<MyObjectBuilder_WorldConfiguration><Mods>{mod_item}</Mods></MyObjectBuilder_WorldConfiguration>")
                payload = modded_world / "Mods/123456789.sbm"
                payload.mkdir(parents=True)
                (payload / "Data.sbc").write_text("pinned mod")
                modded_spec["worldFiles"] = managed.inventory(modded_world)
                modded_path.write_text(json.dumps(modded_spec))
                for host in ("host-1", "host-2"):
                    prepared_mods = managed.prepare(root, modded_path, managed.digest(modded_path), host,
                                                    modded_world, base / (host + "-modded-config"))
                    bundle = managed.read_json(Path(prepared_mods["manifest"]))
                    self.assertEqual(["123456789"], bundle["profileContent"]["modIds"])
                    if bundle["gateway"] is not None:  # the browser row's mods tag and rule (#1529)
                        admission = managed.read_json(Path(prepared_mods["manifest"]).parent / "admission.json")
                        self.assertEqual((1, [123456789]), (admission["modCount"], admission["modIds"]))
                    slot = next(node["slotKey"] for node in bundle["nodes"])
                    self.assertEqual(b"pinned mod", (Path(prepared_mods["manifest"]).parent /
                                     f"seed/{slot}/Mods/123456789.sbm/Data.sbc").read_bytes())
                    # #1397: node seeds share the world seed's mod files instead of copying them.
                    config = Path(prepared_mods["manifest"]).parent
                    self.assertEqual((config / "seed/world/Mods/123456789.sbm/Data.sbc").stat().st_ino,
                                     (config / f"seed/{slot}/Mods/123456789.sbm/Data.sbc").stat().st_ino)
                    self.assertFalse((config / f"seed/{slot}/premade-world/Mods").exists())
                    # SE-2874: the mods in a (writable) world input are copied, so no write to the seeds reaches the input.
                    self.assertFalse((config / "seed/world/Mods/123456789.sbm/Data.sbc").samefile(payload / "Data.sbc"))
                overlay = base / "overlay"
                shutil.copytree(modded_world / "Mods", overlay)
                for file in overlay.rglob("*"):  # Quasar passes its read-only content-store input (#1397)
                    if file.is_file():
                        file.chmod(0o444)
                patched_spec = json.loads(json.dumps(spec))
                patched_spec["profileSettingsXml"] = checkpoint
                patched_spec["modFiles"] = managed.inventory(overlay)
                patched_path = base / "patched-spec.json"
                managed.write_json(patched_path, patched_spec)
                hashed = []
                digest = managed.digest
                with patch.object(managed, "digest", side_effect=lambda path: hashed.append(os.stat(path).st_ino) or digest(path)):
                    patched = managed.prepare(root, patched_path, managed.digest(patched_path), "host-1",
                                              world, base / "patched-config", overlay)
                self.assertEqual(["123456789"], managed.read_json(Path(patched["manifest"]))["profileContent"]["modIds"])
                self.assertIn(b"123456789.sbm", (Path(patched["manifest"]).parent / "seed/world/Sandbox.sbc").read_bytes())
                # SE-2874: the seeds link the read-only payload's files and hash them once in the whole preparation.
                config, mod_file = Path(patched["manifest"]).parent, overlay / "123456789.sbm/Data.sbc"
                for seed in ("world", "node-1"):
                    self.assertTrue((config / f"seed/{seed}/Mods/123456789.sbm/Data.sbc").samefile(mod_file))
                self.assertEqual(1, hashed.count(mod_file.stat().st_ino))
                # Every premade world links one read-only staged copy; the world input is copied, never linked.
                premade = config / "seed/node-1/premade-world/Sandbox.sbc"
                self.assertTrue(premade.samefile(config / "seed/world/Sandbox.sbc"))
                self.assertFalse(premade.samefile(world / "Sandbox.sbc"))
                self.assertEqual(0, premade.stat().st_mode & 0o222)
                self.assertTrue(os.access(world / "Sandbox.sbc", os.W_OK))
                with self.assertRaisesRegex(ValueError, "mod payload hash mismatch"):
                    managed.prepare(root, patched_path, managed.digest(patched_path), "host-1",
                                    world, base / "bad-patch", modded_world)
                (payload / "Data.sbc").unlink()
                modded_spec["worldFiles"] = managed.inventory(modded_world)
                modded_path.write_text(json.dumps(modded_spec))
                with self.assertRaisesRegex(ValueError, "verified local payload"):
                    managed.prepare(root, modded_path, managed.digest(modded_path), "host-1",
                                    modded_world, base / "missing-mod-config")
                # Configs held by fields/static properties and multiple types use schema 2.
                multi_spec = json.loads(json.dumps(spec))
                configs = [{"configType": "Example.FirstConfig", "configuration": {"Value": 1}},
                           {"configType": "Example.SecondConfig", "configuration": {"Value": 2}}]
                multi_spec["pluginConfigurations"] = {"direct-transport": {"configurations": configs}}
                multi_path = base / "multi-spec.json"
                managed.write_json(multi_path, multi_spec)
                multi = managed.prepare(root, multi_path, managed.digest(multi_path), "host-1", world, base / "multi-config")
                canonical = managed.read_json(Path(multi["manifest"]).parent / "config/node-1/canonical.json")
                self.assertEqual(2, canonical["schemaVersion"])
                entry = next(p for p in canonical["plugins"] if p["id"] == "direct-transport")
                self.assertEqual(configs, entry["configurations"])
                # Client frontends: Steam by default; directListen opts into the accept-all Direct
                # Transport frontend for test clusters, with or without Steam. One is required.
                gateway = managed.read_json(Path(results[0]["manifest"]))["gateway"]
                self.assertEqual(["--steam", "0.0.0.0:27016"], gateway["arguments"][:2])
                self.assertNotIn("--direct", gateway["arguments"])
                self.assertEqual("false", gateway["environment"]["CLUSTER_ALLOW_TEST_ACCEPT_ALL"])
                # Two Hosts without exportDataRoots: no world exports, but registry backups still need the export root.
                self.assertNotIn("--export-data-roots", gateway["arguments"])
                index = gateway["arguments"].index("--export-root")
                self.assertEqual(str(base / "host-1-run" / "gateway/exports"), gateway["arguments"][index + 1])
                for steam in (True, False):
                    direct_spec = json.loads(json.dumps(spec))
                    direct_spec["directListen"] = "127.0.0.1:27116"
                    if not steam:
                        del direct_spec["steamListen"]
                    direct_path = base / f"direct-{steam}.json"
                    managed.write_json(direct_path, direct_spec)
                    direct = managed.prepare(root, direct_path, managed.digest(direct_path), "host-1", world, base / f"direct-{steam}-config")
                    gateway = managed.read_json(Path(direct["manifest"]))["gateway"]
                    self.assertEqual(steam, "--steam" in gateway["arguments"])
                    index = gateway["arguments"].index("--direct")
                    self.assertEqual(["--listen", "127.0.0.1:27116"], gateway["arguments"][index + 1:index + 3])
                    # gateway-rs holds the client ports (SE-2684).
                    relay = managed.read_json(Path(direct["manifest"]))["relay"]
                    self.assertEqual([29416], gateway["reservedPorts"])
                    self.assertEqual([27016, 27116] if steam else [27116], relay["reservedPorts"])
                    self.assertEqual("true", gateway["environment"]["CLUSTER_DIRECT"])
                    self.assertEqual("true", gateway["environment"]["CLUSTER_ALLOW_TEST_ACCEPT_ALL"])
                # Plugin shared storage (T-0256): no CLUSTER_SHARED_ROOT unless the spec names the shared
                # mount; a relative path is refused.
                nodes = managed.read_json(Path(results[0]["manifest"]))["nodes"]
                self.assertEqual(
                    {str(base / "host-1-run/voxel-base-cache")},
                    {n["environment"]["CLUSTER_VOXEL_BASE_CACHE"] for n in nodes},
                )
                self.assertTrue(all("CLUSTER_SHARED_ROOT" not in n["environment"] for n in nodes))
                shared_spec = json.loads(json.dumps(spec))
                shared_spec["sharedStorageRoot"] = str(base / "shared-mount")
                managed.write_json(base / "shared.json", shared_spec)
                shared = managed.prepare(root, base / "shared.json", managed.digest(base / "shared.json"), "host-1", world, base / "shared-config")
                nodes = managed.read_json(Path(shared["manifest"]))["nodes"]
                self.assertTrue(nodes)
                self.assertTrue(all(n["environment"]["CLUSTER_SHARED_ROOT"] == str(base / "shared-mount") for n in nodes))
                shared_spec["sharedStorageRoot"] = "relative/shared"
                managed.write_json(base / "shared-relative.json", shared_spec)
                with self.assertRaisesRegex(ValueError, "sharedStorageRoot"):
                    managed.prepare(root, base / "shared-relative.json", managed.digest(base / "shared-relative.json"), "host-1", world, base / "shared-relative-config")
                # SE-2302: with world exports the Gateway's world tool logs on disk under the run, not in TMPDIR
                # (tmpfs on a region host).
                self.assertNotIn("MAGNETAR_WORLD_LOG", gateway["environment"])
                exports_spec = json.loads(json.dumps(spec))
                exports_spec["exportDataRoots"] = [str(base / "exports-data")]
                managed.write_json(base / "exports.json", exports_spec)
                exports = managed.prepare(root, base / "exports.json", managed.digest(base / "exports.json"), "host-1", world, base / "exports-config")
                gateway = managed.read_json(Path(exports["manifest"]))["gateway"]
                self.assertIn("--export-data-roots", gateway["arguments"])
                self.assertEqual(str(base / "host-1-run" / "gateway/world-tool.log"), gateway["environment"]["MAGNETAR_WORLD_LOG"])
                # Node GC (#1246): Server GC with DATAS, unpinned, by default; "workstation" sets it off
                # explicitly; the Gateway keeps the runtime default; anything else is refused.
                nodes = managed.read_json(Path(results[0]["manifest"]))["nodes"]
                self.assertTrue(nodes)
                for n in nodes:
                    self.assertEqual({"1"}, {n["environment"][k] for k in
                        ("DOTNET_gcServer", "DOTNET_GCDynamicAdaptationMode", "DOTNET_GCNoAffinitize")})
                    # SE-3374: called methods are optimized without waiting for a pause in new ones.
                    self.assertEqual("0", n["environment"]["DOTNET_TC_CallCountingDelayMs"])
                gateway = managed.read_json(Path(results[0]["manifest"]))["gateway"]
                self.assertFalse([k for k in gateway["environment"] if k.startswith("DOTNET_")])
                gc_spec = json.loads(json.dumps(spec))
                gc_spec["nodeGarbageCollector"] = "workstation"
                gc_spec["nodeFastTierUp"] = False
                managed.write_json(base / "workstation.json", gc_spec)
                workstation = managed.prepare(root, base / "workstation.json", managed.digest(base / "workstation.json"), "host-1", world, base / "workstation-config")
                nodes = managed.read_json(Path(workstation["manifest"]))["nodes"]
                self.assertTrue(nodes)
                self.assertTrue(all({k: v for k, v in n["environment"].items() if k.startswith("DOTNET_")}
                    == {"DOTNET_gcServer": "0", "DOTNET_TC_CallCountingDelayMs": "64"} for n in nodes))
                tier_spec = json.loads(json.dumps(spec))
                tier_spec["nodeFastTierUp"] = "no"
                managed.write_json(base / "tier-invalid.json", tier_spec)
                with self.assertRaisesRegex(ValueError, "nodeFastTierUp"):
                    managed.prepare(root, base / "tier-invalid.json", managed.digest(base / "tier-invalid.json"), "host-1", world, base / "tier-invalid-config")
                # SE-1830: every node (the WA on host-2 too) gets Magnetar's log limits by default, or the spec's.
                for result in results:
                    arguments = managed.read_json(Path(result["manifest"]))["nodes"][0]["arguments"]
                    self.assertEqual(["-logMaxAgeDays", "14", "-logMaxSizeMB", "1024"], arguments[-4:])
                log_spec = json.loads(json.dumps(spec))
                log_spec["logRetention"] = {"maxAgeDays": 3, "maxSizeMB": 0}
                managed.write_json(base / "logs.json", log_spec)
                for host in ("host-1", "host-2"):
                    logs = managed.prepare(root, base / "logs.json", managed.digest(base / "logs.json"), host, world, base / f"logs-{host}")
                    arguments = managed.read_json(Path(logs["manifest"]))["nodes"][0]["arguments"]
                    self.assertEqual(["-logMaxAgeDays", "3", "-logMaxSizeMB", "0"], arguments[-4:])
                for i, bad in enumerate(({"maxAgeDays": -1}, {"maxSizeMB": 1.5}, {"maxSizeMB": "10"}, {"maxSizeMB": True},
                                         {"maxDays": 3}, 14)):
                    log_spec["logRetention"] = bad
                    bad_path = base / f"logs-bad-{i}.json"
                    managed.write_json(bad_path, log_spec)
                    with self.assertRaisesRegex(ValueError, "logRetention"):
                        managed.prepare(root, bad_path, managed.digest(bad_path), "host-1", world, base / f"logs-bad-{i}")
                gc_spec["nodeGarbageCollector"] = "concurrent"
                managed.write_json(base / "gc-invalid.json", gc_spec)
                with self.assertRaisesRegex(ValueError, "nodeGarbageCollector"):
                    managed.prepare(root, base / "gc-invalid.json", managed.digest(base / "gc-invalid.json"), "host-1", world, base / "gc-invalid-config")
                no_frontend = json.loads(json.dumps(spec))
                del no_frontend["steamListen"]
                managed.write_json(base / "no-frontend.json", no_frontend)
                with self.assertRaisesRegex(ValueError, "client frontend"):
                    managed.prepare(root, base / "no-frontend.json", managed.digest(base / "no-frontend.json"), "host-1", world, base / "no-frontend-config")
                collision = json.loads(json.dumps(spec))
                collision["directListen"] = "127.0.0.1:27016"
                managed.write_json(base / "collision.json", collision)
                with self.assertRaisesRegex(ValueError, "gateway port collision"):
                    managed.prepare(root, base / "collision.json", managed.digest(base / "collision.json"), "host-1", world, base / "collision-config")
                # Hot spares (#1195): a regular node marked spare reaches managed.json; a spec without it is unchanged.
                slots = managed.read_json(Path(results[0]["manifest"]).parent / "managed.json")["slots"]
                self.assertTrue(all("spare" not in slot for slot in slots))
                spare_spec = json.loads(json.dumps(spec))
                spare_spec["nodes"].append({"slotKey": "node-2", "nodeId": "node-2", "host": "host-1", "role": "regular",
                    "catalogSlot": 3, "backend": "127.0.0.1:28419", "control": "127.0.0.1:29419", "spare": True})
                managed.write_json(base / "spare.json", spare_spec)
                spared = managed.prepare(root, base / "spare.json", managed.digest(base / "spare.json"), "host-1", world, base / "spare-config")
                slots = managed.read_json(Path(spared["manifest"]).parent / "managed.json")["slots"]
                self.assertEqual({"node-2"}, {slot["node"] for slot in slots if slot.get("spare")})
                self.assertEqual(2, len(managed.read_json(Path(spared["manifest"]))["nodes"]))
                for index, change, error in ((1, {"spare": True}, "only regular nodes"), (0, {"spare": "yes"}, "only regular nodes"),
                                             (0, {"spare": True}, "not a hot spare")):
                    invalid = json.loads(json.dumps(spec))
                    invalid["nodes"][index].update(change)
                    managed.write_json(base / f"spare-invalid-{index}-{error[:3]}.json", invalid)
                    path = base / f"spare-invalid-{index}-{error[:3]}.json"
                    with self.subTest(change=change), self.assertRaisesRegex(ValueError, error):
                        managed.prepare(root, path, managed.digest(path), "host-1", world, base / (path.stem + "-config"))
                # Restore rotates credentials, not game/plugin/world inputs. New secret
                # references alone produce the new revision required by Host/Registry.
                restored_spec = json.loads(json.dumps(spec))
                for field in ("joinTokenEnvironmentVariable", "adminTokenEnvironmentVariable",
                              "adminTokensFileEnvironmentVariable"):
                    restored_spec[field] = "RESTORED_" + restored_spec[field]
                for host in restored_spec["hosts"]:
                    host["executorTokenEnvironmentVariable"] = "RESTORED_EXECUTOR_TOKEN"
                restored_path = base / "restore-spec.json"
                managed.write_json(restored_path, restored_spec)
                restored_sha = managed.digest(restored_path)
                restored_results = [managed.prepare(root, restored_path, restored_sha, host,
                    world, base / (host + "-restore-config")) for host in ("host-1", "host-2")]
                self.assertNotEqual(results[0]["revision"], restored_results[0]["revision"])
                self.assertEqual(restored_results[0]["revision"], restored_results[1]["revision"])
                self.assertEqual(restored_results[0], managed.prepare(root, restored_path,
                    restored_sha, "host-1", world, base / "host-1-restore-config"))
                # A runtime that has its registry keeps it: an update's bundle seeds none.
                (base / "host-1-run/gateway/registry").mkdir(parents=True)
                kept = managed.prepare(root, spec_path, sha, "host-1", world, base / "kept-registry")
                self.assertNotIn("gateway/registry", managed.read_json(Path(kept["manifest"]))["initialDirectories"])
                shutil.rmtree(base / "host-1-run")
                # A world split before SE-2946 has no units-seed/, and a cluster starts only on units.
                old_world = base / "old-world"
                shutil.copytree(world, old_world, ignore=shutil.ignore_patterns("units-seed"))
                old_spec = {**spec, "worldFiles": managed.inventory(old_world)}
                managed.write_json(base / "old.json", old_spec)
                with self.assertRaisesRegex(ValueError, "no units-seed"):
                    managed.prepare(root, base / "old.json", managed.digest(base / "old.json"), "host-1", old_world,
                                    base / "old-config")
                check.return_value.returncode = 2
                check.return_value.stderr = "upgrade required"
                with self.assertRaisesRegex(ValueError, "SDK is incompatible"):
                    managed.prepare(root, spec_path, sha, "host-1", world, base / "rejected")
                self.assertFalse((base / "rejected").exists())
                check.return_value.returncode = 0
                manifest = Path(results[0]["manifest"])
                bundle = managed.read_json(manifest)
                bundle["nodes"][0]["arguments"].append("unapproved")
                manifest.write_text(json.dumps(bundle))
                with self.assertRaisesRegex(ValueError, "differs"):
                    managed.prepare(root, spec_path, sha, "host-1", world, manifest.parent)


if __name__ == "__main__":
    unittest.main()
