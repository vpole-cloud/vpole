# How vPole is organized

You work in a tenant. It holds resource groups, and each group holds the resources of one application.

## Tenants

A tenant is a workspace with its own members, groups and resources. Nothing in it is visible to other tenants. Its
name is at the top of the menu, with your role below it. If you belong to several tenants, switch between them there.

When a platform administrator creates your account, you get a tenant of your own and you are its Owner. When you
accept an invitation, you join the tenant that invited you.

## Groups and resources

A resource is something that runs or is stored for you, such as a web service, a database or a secret. Every resource
belongs to one [resource group](../../resource-groups/guide/resource-groups.md).

The menu lists resources by type, from all the groups that you have access to. The page of a group shows the resources
of one application together.

## Roles

A member has a role in the whole tenant, roles in selected groups, or both. Each role includes the ones above it.

| Role   | What it adds                                                                            |
| ------ | --------------------------------------------------------------------------------------- |
| Viewer | See resources, their state and their logs                                               |
| Member | Create, change and delete resources                                                     |
| Admin  | Read and replace the passwords of PostgreSQL and the keys of SeaweedFS, restore backups |
| Owner  | Give the role Owner to others and take it away                                          |

Some work concerns the whole tenant, so a role in a group does not allow it:

- Seeing Members, Domains, GitOps and Integrations needs any role in the whole tenant.
- Creating a group and reserving a domain zone need the role Member.
- Inviting members, changing GitOps and Integrations, deleting a group and reading the activity of the tenant need the
  role Admin.
- Owner is always a role in the whole tenant. A tenant keeps at least one.

A platform administrator looks after the installation. That gives no access to the resources of your tenant.

## Quota

A tenant can have a quota. It limits CPU, memory, the number of instances, the number of resources of each type and the
space on disks. vPole refuses a change that would go over it.

---

Next: [Resource groups](../../resource-groups/guide/resource-groups.md).
