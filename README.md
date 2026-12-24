# Console mockups, December 2026

Mockups of the vPole console, accepted by the maintainer on 2026-12-24. The issues of
[#269](https://github.com/vpole-cloud/vpole/issues/269) link to them. This branch holds only these files. It is never merged,
and must not be deleted while an issue links to it.

Download an HTML file and open it in a browser: the bar at the top switches between screens and between the light and dark
theme. The pictures show the light theme unless the name says otherwise.

| File | Screens |
| --- | --- |
| `overview-list-resource.html` | Overview with few and with many resources, a list, a PostgreSQL page |
| `web-service.html` | Web service: Overview, Deployments, Logs, Connections, connecting a resource, Configuration |
| `create-group-integrations.html` | Resource group, new resource, web service from Git, new database, YAML, Integrations |

All names and data are invented. The mockups show layout, wording and style; an issue decides what is built and when, and wins
where it differs. Some screens need data that the API does not return yet.

## Rules of the look

- Navy is the base. Yellow is a rare accent for the current place and the main action on navy; it is never text on a light
  background and never a warning.
- Teal, striped blue and coral mean only a state: ready, updating, needs attention. A state always has an icon and a word too.
- The field with the sun appears only on Overview. Lists, forms and resource pages stay calm.
- One status beside the name of a resource. Internal details are under "Deployment details".

The HTML files embed the Fixel font by MacPaw under the SIL Open Font License, see `Fixel-OFL.txt`.
