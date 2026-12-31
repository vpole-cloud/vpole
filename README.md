# Console mockups, December 2026

Mockups of the vPole console, accepted by the maintainer since 2026-12-24. The issues of
[#269](https://github.com/vpole-cloud/vpole/issues/269) link to them. This branch holds only these files. It is never merged,
and must not be deleted while an issue links to it.

Download an HTML file and open it in a browser: the bar at the top switches between screens and between the light and dark
theme. The pictures show the light theme unless the name says otherwise.

| File | Screens |
| --- | --- |
| `overview-list-resource.html` | Overview with few and with many resources, a list, a PostgreSQL page |
| `web-service.html` | Web service: Overview, Deployments, Logs, Connections, connecting a resource, Configuration |
| `create-group-integrations.html` | Resource group, new resource, web service from Git, new database, YAML, Integrations |
| `entry-and-empty.html` | Sign-in, signed out, session ended, sign-in unavailable, invitation, no tenant, new tenant, states and texts of empty lists |
| `administration.html` | Administration: first start, connecting the cluster, overview, tenants, new tenant, one tenant, cluster, its credentials, network isolation, compute profiles, storage, and a tenant's form while new applications are paused |
| `admin-area-*.png` | Administration area ([#605](https://github.com/vpole-cloud/vpole/issues/605)), accepted on 2026-12-31, pictures only. They win over `administration.html` where both show the same page: the size of a compute profile is fixed after creation, the refusal to delete it, a form that cannot create yet, the entry "Administration" at the bottom of the tenant menu, an administrator without a tenant; the cluster with its last check, network isolation with both questions, three kinds of credentials, a refused base domain; a phone. In the console the token and the kubeconfig are hidden like every secret value |
| `private-access-and-profile.html` | Private Access: own access, everyone's access, none; the Access section of a database with giving, given, nobody and turned off; a member's page; the user's profile |
| `functions.html` | Functions: list, empty list, creation with a timer and with an HTTP handler, Overview, Runs, Deployments, Configuration, a function that did not start; detecting the handlers of an image ([#367](https://github.com/vpole-cloud/vpole/issues/367)): start, reading, found, failed, a new image |
| `activity-and-small-admin.html` | Activity of a tenant, of one resource as a member sees it, and without results; administration: Activity of the installation, public addresses, volumes, restoring the owner of a tenant |
| `guide-and-introduction.html` | Guide ([#241](https://github.com/vpole-cloud/vpole/issues/241)): its page, two articles, an article without access, Guide without a tenant, articles in search, a link from an empty list; the introduction ([#242](https://github.com/vpole-cloud/vpole/issues/242)): the offer, five steps that work by click and keyboard, afterwards |
| `first-application.html` | Deploy your first application ([#243](https://github.com/vpole-cloud/vpole/issues/243)), accepted on 2026-12-31: the offer on Overview and in the Guide, five steps beside the real pages, an own value of the reader, a failure, a missing compute profile for an administrator and for a member, closed and resumed, a phone. The image is the ready nginx; the own page in `first-application-open.png` is only a later option |
| `telemetry.html` | Telemetry destinations ([#198](https://github.com/vpole-cloud/vpole/issues/198)): list, empty list, creation, a destination that is not used, delivers, fails or is in use, the reasons of failures; the choice of a service and of PostgreSQL, the metrics port of a web service, the default of a group |
| `monitoring-sketch.html` | **Sketch**, details may change when the telemetry stack is chosen ([#200](https://github.com/vpole-cloud/vpole/issues/200)): live logs, logs of a period, metrics of a web service and of PostgreSQL, a list of traces, one trace, what to say when there is nothing to show |

The section Monitoring of the sketch replaces the section Logs that `web-service.html` shows.

One installation manages one cluster ([#356](https://github.com/vpole-cloud/vpole/issues/356)), so no screen names or offers a cluster to choose.

The menu entries Private Access, Functions and Telemetry, and Guide and the phone's search icon in the top bar, were added last, so the older files do not show them. Private Access is hidden while Private Access is turned off. The
mockups write the command as `vpole`; until [#127](https://github.com/vpole-cloud/vpole/issues/127) renames it, it is `pole`.

All names and data are invented. The mockups show layout, wording and style; an issue decides what is built and when, and wins
where it differs. Some screens need data that the API does not return yet.

## Rules of the look

- Navy is the base. Yellow is a rare accent for the current place and the main action on navy; it is never text on a light
  background and never a warning.
- Inside the console, teal, striped blue and coral mean only a state: ready, updating, needs attention. A state always has an icon
  and a word too.
- The field with the sun appears on Overview and on the pages outside the console, such as sign-in and an invitation. Lists, forms
  and resource pages stay calm.
- Outside the console the scene follows the session: the sun is up over a teal field to come in, low over a dark field without a
  session or a tenant, and absent when sign-in is unavailable. The text always says the same in words.
- An empty list says in one sentence what the resource is for and offers its create action, if the user may create it. Only this
  message has a picture; a filter without results, a failure and an empty page do not.
- Administration has its own menu with a yellow frame instead of the tenant selector, because its changes affect the whole
  installation. It never shows what a tenant runs. One entry at the bottom of the tenant menu leads there and stays in sight.
- What belongs to one tenant is in the menu of that tenant. The profile holds only what belongs to the person: name, email, tenants,
  theme and the link to password settings.
- Use the words that developers know, such as trigger, cron, public or scale to zero, and explain them in a hint beside the label. Do not
  replace them with simpler words.
- A chart uses stronger blue and red than the state colors, so that thin bars stay readable, and has a legend and a table view.
- A record in Activity is one sentence: who, what, which resource, when. It opens to the old and new values and the request.
- Step-by-step help stands beside the real page; on a narrow screen it is a bar that opens and closes. It may fill a field, but only the person sends a form, and a value
  that the person typed is replaced only by a button that says so.
- Guide is in the top bar, because it belongs to every user, also without a tenant. The introduction is offered and never starts by itself.
- The delivery state of telemetry belongs to the destination. It never changes the status of a service that sends data there.
- Logs, metrics and traces of a resource are one section, Monitoring, with one period for all three.
- One status beside the name of a resource. Internal details are under "Deployment details".

The HTML files embed the Fixel font by MacPaw under the SIL Open Font License, see `Fixel-OFL.txt`.
