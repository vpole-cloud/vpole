# Web services

A web service runs an application all the time, from a container image or from your code.

## When to use it

There are two kinds:

- **Answers requests**: a website, an API or any other application that listens on a port.
- **Works in the background**: an application that nobody opens, for example one that takes tasks from a queue. It has no
  port and no address, so nothing can connect to it. It can still connect to other resources, such as a database.

Keep the data of the application in a database or in SeaweedFS. A file that the application writes to its own disk is
lost when the instance is replaced, and each instance has its own files.

## What it needs

- The [role](../../tenants/guide/organization.md#roles) Member or higher in the group of the service.
- A container image, or a GitHub repository whose account is connected in **Integrations**. To choose a
  repository and branch that the tenant already uses, you also need any role in the whole tenant. To use another
  repository or branch, you need the role Admin there.
- For a repository, a Dockerfile. When you choose a branch, vPole can take the file from it or suggest one for a .NET or
  Node.js project. Otherwise, write it yourself. vPole keeps its own copy and builds with that.
- An image that does not run as root. `USER 1000` in the Dockerfile works. When the image names its user, such as
  `USER app`, or runs as root, enter a number above 0 in **User ID**, for example the number of that user.
- A way to see that the application is healthy: a path that answers over HTTP, a port that accepts connections, or a
  command. vPole sends traffic to an instance only while this check succeeds. The default is the path `/`. You can turn the
  check off, but then vPole cannot know whether the application works. An application that works in the background has no
  check until you choose one. A command fits best: it ends with the code 0 while all is well.

## Create a service

1. On the **Web services** page, choose **New service**, then **Container image** or **Git repository**.
2. Enter the image, or select the repository, the branch and how to build it.
3. Enter a name and select the group. Choose **Answers requests** or **Works in the background**. For the first one,
   enter the port that the application listens on in **Application port**.
4. Open **More settings** to choose the number of **Instances**, the **Compute profile**, which sets CPU and memory for
   each of them, the command that starts, and the health check.
5. Choose **Create service**, or **Create and build** for a repository.

Only connected resources can open a service that answers requests, unless you choose otherwise in **Who can open it**. See
[Public addresses and domains](../../domains/guide/public-addresses.md).

## Connect it to other resources

A service reaches a database or another service only through a connection. If the resource is in another group, you need
the role Member or higher in both groups. A service from Git can be connected after its first build. In the
**Connections** section of the service:

1. Choose **Connect a resource** and select the resource or the secret.
2. Check the names of the environment variables that receive the address and the password. Empty
   the field of a value that the application does not need.
3. Choose **Connect**. vPole opens the network access, gives the service the secret and rolls out the variables.

vPole proposes a name for the connection and one for the access to the secret. You can change both under
**More settings** before you connect.

To share a password that vPole created, such as the one of a PostgreSQL database, you need the role Admin in the group.
A Member can connect the address, and an Admin adds the password later with **Edit**. **Not complete** in the list
means that a step is missing: **Finish** does the rest.

From another group a service gets the address alone, because of the
[limit for secrets](../../resource-groups/guide/resource-groups.md#limits).

Connections to the internet are blocked until you turn on **The application may call addresses on the internet**,
when you create the service or later in its **Configuration** section.

## Change it

Change the settings in the **Configuration** section and choose **Save and roll out**. Every such change, a new image and
a new build make a new release. The **Deployments** section lists them.

- vPole does not build after a push to Git. Choose **Deploy latest commit** to build and deploy it.
- A change of the Dockerfile in Git does not change the build. Change the copy under **Dockerfile** in the
  **Configuration** section, then choose **Deploy latest commit**.
- **Roll back to this** makes a new release from an earlier one. It does not change data in databases or the values of
  secrets. A service that vPole builds from Git cannot roll back: revert the commit, or your change of the Dockerfile in
  vPole, and choose **Deploy latest commit**.

## When it does not start

The **Overview** section says which release runs and why the newest one does not start. While a new release does not
become ready, the earlier one keeps answering.

The **Logs** section shows what the application writes. Logs are available only while the instance exists.

## Limits

- The name, the group and the isolation scope cannot be changed later.
- A service that was created from an image cannot switch to a Git repository.

---

Next: [Public addresses and domains](../../domains/guide/public-addresses.md).
