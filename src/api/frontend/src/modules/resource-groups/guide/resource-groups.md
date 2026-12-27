# Resource groups

A resource group keeps the parts of one application together.

## When to use it

Create one group for each application: its web services, databases, storage and secrets. The page of the group
then shows them in one picture, with their state and the connections between them.

Use separate groups when different people work on the parts: a member can have a role in one group and no access to
the others. Keep a test copy of an application in its own group too.

## What it needs

- A name, which cannot be changed later.
- The [role](../../tenants/guide/organization.md#roles) Member or higher in the whole tenant. A role in one group is
  not enough to create another group.

## Connections

A group does not open the network. A resource reaches another one only through a connection, even inside one group.
A connection can lead to a resource in another group. To create it, you need the role Member or higher in both.

## Isolation scopes

Resources of a group run in one Kubernetes namespace, its default isolation scope. Most groups need only that one.
Add a scope on the **Isolation** page of the group to keep some resources in a separate namespace. You choose the
scope when you create a resource.

## Limits

- Every resource belongs to one group and cannot move to another one.
- A web service can use only the secrets of its own group and isolation scope.
- A group can be deleted only when it is empty, and only by an Admin or Owner of the whole tenant. The roles that
  members have in this group end with it.
- The [quota](../../tenants/guide/organization.md#quota) belongs to the tenant. A group has none of its own.

---

Next: [Web services](../../web-services/guide/web-services.md).
