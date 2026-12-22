# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import tempfile
import unittest
from pathlib import Path

import project_map

EVENT = """
[EntityName("pole.shops/v1/shop-opened")]
public sealed record ShopOpenedEvent(
    string Id,
    ShopKind Kind = default(ShopKind),
    EventCore EventCore
) : IPoleEvent;

public sealed record ShopSnapshot(string Id);
"""
FSHARP_EVENT = """
type ShopSpec = { Size: int }

type ShopClosedEvent =
    { EventCore: EventCore }

    interface IPoleEvent with
        member this.EventCore = this.EventCore
"""


class ProjectMapTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        (self.root / "docs").mkdir()
        self.write(project_map.ROLES, """
            ["Shops"] = FeatureRole.Platform,
            ["Orders"] = FeatureRole.BuiltIn,
        """)
        self.write("src/features/Shops/README.md", "# Shops\n\nShops owns\nthe shops. It has more to say.\n")
        self.write("src/features/Orders/README.md", "# Orders\n\nOrders owns orders.\n\n## More\n")
        self.project("Shops", "Contracts")
        self.project("Shops", "Events")
        self.write("src/features/Shops/Shops.Events/ShopOpenedEvent.cs", EVENT)
        self.project("Orders", "Application", "../../Shops/Shops.Contracts/Shops.Contracts.csproj",
                     r"..\..\Shops\Shops.Events\Shops.Events.csproj", "../../../shared/Database/Database.csproj")
        self.consumer("ShopOpenedEvent")

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)

    def project(self, feature, role, *references):
        items = "".join(f'<ProjectReference Include="{item}" />' for item in references)
        self.write(f"src/features/{feature}/{feature}.{role}/{feature}.{role}.csproj",
                   f"<Project><ItemGroup>{items}</ItemGroup></Project>")

    def consumer(self, *events, project="Orders.Application"):
        interfaces = ",\n    ".join(f"IConsumer<{event}>" for event in events)
        self.write(f"src/features/Orders/{project}/Consumer.cs", f"public sealed class Consumer() : {interfaces};")

    def assert_error(self, pattern):
        with self.assertRaisesRegex(project_map.MapError, pattern):
            project_map.render(self.root)

    def test_map_shows_roles_purposes_contracts_and_events_between_features(self):
        text = project_map.render(self.root)
        self.assertIn("| [Shops](../src/features/Shops/README.md) | Platform | Shops owns the shops. | none |", text)
        self.assertIn("| [Orders](../src/features/Orders/README.md) | Built-in | Orders owns orders. | Shops |", text)
        self.assertIn("    Shops --> Orders\n", text)
        self.assertIn("| `ShopOpenedEvent` | Shops | Orders |", text)

    def test_fsharp_events_and_consumers_are_included(self):
        self.write("src/features/Shops/Shops.Events/ShopClosedEvent.fs", FSHARP_EVENT)
        self.write("src/features/Orders/Orders.Application/Closed.fs", "    interface IConsumer<ShopClosedEvent> with")
        self.assertIn("| `ShopClosedEvent` | Shops | Orders |", project_map.render(self.root))

    def test_own_events_tests_and_comments_are_left_out(self):
        self.project("Orders", "Events")
        self.write("src/features/Orders/Orders.Events/Placed.cs", "public record PlacedEvent(EventCore Core) : IPoleEvent;")
        self.consumer("PlacedEvent")
        self.write("src/features/Orders/Orders.Application/Old.cs", "// : IConsumer<ShopOpenedEvent>")
        self.project("Orders", "Tests", "../../Shops/Shops.Contracts/Shops.Contracts.csproj")
        self.consumer("ShopOpenedEvent", project="Orders.Tests")
        self.assertNotIn("Shops --> Orders", project_map.render(self.root))
        self.assertNotIn("Event` |", project_map.render(self.root))

    def test_what_cannot_be_placed_is_an_error(self):
        self.consumer("UnknownEvent")
        self.assert_error("consumes UnknownEvent")
        for form in ("Batch<ShopOpenedEvent>", "global::Shops.ShopOpenedEvent"):
            with self.subTest(form=form):
                self.consumer(form)
                self.assert_error("Cannot read every consumed event in .*Consumer.cs")
        self.consumer("ShopOpenedEvent")
        self.project("Orders", "Domain", "$(Features)/Shops/Shops.Contracts/Shops.Contracts.csproj")
        self.assert_error("Orders.Domain.csproj references .*use a literal path")
        self.project("Orders", "Domain")
        self.write("src/features/Shops/Shops.Events/Odd.cs", "public partial interface Odd<T> : IPoleEvent;")
        self.assert_error("Cannot read every integration event in .*Odd.cs")

    def test_every_feature_needs_a_role(self):
        self.write(project_map.ROLES, '["Shops"] = FeatureRole.Platform,')
        self.assert_error("no role for: Orders")

    def test_readme_must_open_with_a_short_plain_sentence(self):
        readme = "src/features/Orders/README.md"
        for text, error in {
            "# Orders\n\n## Workspace\n\nText.\n": "must open with a title",
            "# Orders\n": "must open with a title",
            "# Orders\n\nOrders uses [shops](../Shops/README.md).\n": "without links",
            "# Orders\n\n" + "word " * 60 + "end.\n": "keep it under",
        }.items():
            with self.subTest(error=error, text=text[:30]):
                self.write(readme, text)
                self.assert_error(error)
        (self.root / readme).unlink()
        self.assert_error("Orders/README.md is missing")

    def test_check_fails_until_the_map_is_written_again(self):
        with self.assertRaisesRegex(project_map.MapError, "out of date"):
            project_map.check(self.root)
        self.write(project_map.MAP, project_map.render(self.root))
        project_map.check(self.root)
        self.write("src/features/Orders/README.md", "# Orders\n\nOrders changed.\n")
        with self.assertRaisesRegex(project_map.MapError, "--write"):
            project_map.check(self.root)

    def test_committed_map_is_current(self):
        project_map.check()


if __name__ == "__main__":
    unittest.main()
