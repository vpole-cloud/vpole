# Public addresses and domains

A public web service gets a generated address. Reserve a domain zone to give it an address that people can remember.

## When to use it

A web service is private until you open it to the internet: set **Who can open it** to **Everyone on the internet**,
when you create it or later in its **Configuration** section.

vPole then generates a long address for it, which is enough for a test.

For an address that you give to others, reserve a zone. For example, if the domain of your installation is
`apps.example.com`, the zone `shop` lets your services use `shop.apps.example.com` and `api.shop.apps.example.com`.

## What it needs

- An installation with public access. A platform administrator sets it up.
- To reserve a zone, the [role](../../tenants/guide/organization.md#roles) Member or higher in the whole tenant.
- To add an address, the role Member or higher in the group of the service, and any role in the whole tenant to see the
  zones.

## Add an address

1. On the **Domains** page, choose **Reserve zone** and enter its name, such as `shop`.
2. Open the web service and go to its **Configuration** section.
3. Choose **Add an address**, enter the first part of the address, such as `api`, and choose the zone. Enter `@` to use
   the name of the zone itself.
4. Choose **Add address**. vPole saves it at once and rolls it out. If the service waits for its first build, the
   address comes with that.

Both forms also have a technical name, which vPole suggests. Git declarations use it, and it cannot be changed later. A
service can have several addresses. The generated one stays.

The page of a zone lists its addresses, each with its web service.

## When an address does not open

The **Configuration** section shows the state of each address. **Set up** means that the cluster has it,
**Being set up** that its deployment still runs, and **Not set up** that the deployment failed. The **Deployments**
section then says why.

vPole does not check the DNS record or the certificate for HTTPS. If an address is set up and still does not open, ask a
platform administrator to check both.

## Limits

- Every address is below the domain of the installation. You cannot attach a domain of your own, such as
  `www.example.com`.
- The generated address cannot be removed while the service is public.
- Remove the addresses that you added before you make a service private. vPole refuses the change until then. The
  generated address goes with it.
- A zone can be removed only when it has no addresses. Its page says how many it has: open **More actions** and choose
  **Remove zone**.
