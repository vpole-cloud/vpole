# Public addresses and domains

A public web service gets a generated address. Reserve a domain zone to give it an address that people can remember.

## When to use it

A web service is private until you open it to the internet:

- When you create it, set **Exposure** to **Public**.
- Later, in its **Configuration** section, set **Who can open it** to **Everyone on the internet**.

vPole then generates a long address for it, which is enough for a test.

For an address that you give to others, reserve a zone. For example, if the domain of your installation is
`apps.example.com`, the zone `shop` lets your services use `shop.apps.example.com` and `api.shop.apps.example.com`.

## What it needs

- An installation with public access. A platform administrator sets it up.
- To reserve a zone, the [role](../../tenants/guide/organization.md#roles) Member or higher in the whole tenant.
- To add an address, the role Member or higher in the group of the service, and any role in the whole tenant to see the
  zones.

## Add an address

1. On the **Domains** page, choose **Reserve zone** and enter the label of the zone, such as `shop`.
2. Open the web service and go to its **Configuration** section.
3. Select the zone and enter the first part of the address, such as `api`. Enter `@` to use the name of the zone itself.
4. Choose **Attach alias**.

Both forms also ask for a technical name. It identifies the zone or the address in vPole and cannot be changed later.
A service can have several addresses. The generated one stays.

## When an address does not open

The console shows whether vPole applied the address in the cluster. It does not check the DNS record or the certificate
for HTTPS. If the deployment is healthy and the address still does not open, ask a platform administrator to check both.

## Limits

- Every address is below the domain of the installation. You cannot attach a domain of your own, such as
  `www.example.com`.
- The generated address cannot be removed while the service is public.
- Remove the addresses that you added before you make a service private. vPole refuses the change until then. The
  generated address goes with it.
- A zone can be removed only when no service uses it.
