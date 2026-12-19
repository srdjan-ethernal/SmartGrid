# Ethernal Smart Grid: proposal for a distribution system operator

Proposal for discussion, December 2026. Parts marked **[to be agreed]** are completed together with the utility.

## Summary

Ethernal Smart Grid is a distribution management system for an electricity distribution utility. One product covers the control room, outages, work orders and field crews, assets, network planning and smart meters. It is built for large networks: the design target is a utility with about 37,000 substations, divided into control regions that keep working on their own when the connection to the centre or to the business network is lost.

The system works in nine languages: English, Serbian, Spanish, French, German, Portuguese, Russian, Chinese and Arabic (right to left). The language is chosen once for the whole installation, and the utility can review and correct the translations itself.

We propose to start with one region in **monitoring-only mode**: the system receives the utility's network and measurements, sends no commands, and its results are compared with the system the utility uses today. Control is handed over only after that trial succeeds, device by device, with a crew on site.

## What the system does

### Control room

- Single-line diagram and geographic map of the network, with real routes of lines and cables.
- Load flow every second, alarms, journal, shift handover, control centre report.
- Primary network (110 and 35 kV) with meshed operation, primary substations of 10 and 20 kV, bus sections and couplers.
- Fault isolation and service restoration (FLISR): the plan isolates the fault, frees capacity on a full backup feeder, checks protection reach and solar generation, and is carried out by the dispatcher or automatically.
- Fault location from measured currents, fault indicators and protection recordings (COMTRADE). It learns from what crews find on site.
- Earth faults, protection settings and fault currents, setting groups, islanded operation with batteries.
- Interlocks that refuse unsafe commands. A command is never repeated by itself, also not after a switch to the backup server.

### Outages and customers (OMS)

- Outages, customer calls by metering point or address, areas without supply on the map.
- Notices of planned outages, a public page for customers, important customers (hospitals, water supply) flagged on every outage.
- Restoration time estimate, post-fault analysis, SAIDI and SAIFI and the report for the regulator.
- Storm mode with priorities and crew assignment.

### Work orders and field crews (WOM)

- Work orders, crews, switching programs for planned works with approval by a second person.
- Phone application for crews: their orders, the map, the calculated fault location, materials and hours. It keeps working without signal and sends everything when the connection returns.
- Permits to work are issued only by the dispatcher.

### Assets

- Equipment register, inspections, maintenance, warehouse.
- Condition index and failure risk, repeated faults turned into proposals, investment plan.
- Transformer ageing and permitted load by temperature (IEC 60076-7), from the factory heat-run data.

### Planning and analysis

- N-1 check of feeders and primary substations, hosting capacity, network development plan.
- Load forecast per feeder from measurements, congestion management, load shedding on request of the transmission operator.
- Voltage, voltage quality, Volt/VAR optimisation, capacitors and regulators.
- State estimation, losses by month, management overview.

### Smart meters

- Energy by substation and feeder from meter registers, technical and non-technical losses.
- Points worth an inspection for electricity theft.
- Low-voltage phase imbalance: substations whose single-phase customers sit mostly on one phase, and which customers to move to even it out.
- Meters that report loss of voltage show faults in the low-voltage network that the control room does not see otherwise.

### Connections to other systems

| Area | Standards and formats |
|---|---|
| Field equipment | IEC 60870-5-104, DNP3, IEC 61850 (MMS, reports, file transfer), MQTT sensors |
| Other control centres | ICCP / TASE.2 |
| Network model | CIM (IEC 61968/61970) import and export, Excel templates, GIS reconciliation |
| Billing, meters, contact centre | REST API with a key per system |

### Operation and security

- Two servers per region on one database; the backup took over in 16 s in the test. A second site can take over with its own copy of the database.
- Nightly backup with an automatic restore test.
- Roles, rights per region, two-step sign-in, separate networks for commands, a sealed journal of every action.
- Changes of the network model are approved by a second user and can be rolled back at once.
- Training room: an instructor sets faults and failures on a copy of the network; nothing from an exercise can reach the equipment.

## Architecture in brief

The network is divided into control regions. Each region has its own servers, calculation, interlocks and connection to the equipment. Outages, work orders, assets, users and the network model are shared through the centre, which sees the whole distribution but has no path to the equipment. The business network never sends commands.

![The system divided into zones, the centre and the regions](slike/sistem-en.svg)

Technology: .NET 10, a web application (no installation on dispatcher workstations), PostgreSQL or SQLite, Windows servers. The full design is in the document *Ethernal Smart Grid system architecture*.

## What has been measured, and what has not

We separate what has been tested from what still depends on the utility's data and equipment.

| Tested | Result |
|---|---|
| Calculation on an artificial network of 37,237 substations | Full cycle 47 ms; the cycle runs once a second |
| 100 faults at the same time on a network of that size | Commands kept running, under 1 s each |
| Centre and five regions of 7,556 substations as separate processes | Loss of a region, the centre or the database did not stop the others |
| Backup server in the same region | Took over in 16 s; no command repeated |
| 8,000 IEC 61850 devices reporting | About 0.4 s per round, about 80,000 values per second |
| 1.6 million meter readings a day | Processed in about 6 minutes |

| Not yet tested | Why, and how it is closed |
|---|---|
| Accuracy of the calculation on a real network | Needs the network and measurements of one region; closed in the monitoring trial |
| Protocols with the utility's own devices | Tested with our simulators and test devices only; closed in the first connection to equipment |
| Two separate sites over a real link | Tested on one computer; closed at installation |
| Load forecast and loss savings on real feeders | Needs months of measurements |
| Translations | Made with machine assistance and checked for terminology; to be reviewed by the utility's own engineers with the built-in review tool |

## How we would work

1. **Discovery.** What the utility already uses: SCADA, GIS, billing, meters, contact centre, protection settings. This decides whether we control the equipment directly or through the existing SCADA.
2. **Data of one region.** The utility receives a list of required data with templates and a program that checks the delivered data on its own. We import the region and agree on the corrections.
3. **Monitoring-only trial.** The server receives positions and measurements but cannot send a command. It compares itself with the existing system every day and counts the days without disagreement.
4. **Commissioning.** Control is switched on after the trial. Each device is tested with a crew on site before the system sends it commands. Automatic FLISR is enabled after acceptance of the region.
5. **Rollout.** Further regions follow the same steps; the centre joins them into one picture of the distribution.

The duration of each step depends on the size of the region and on access to data and equipment **[to be agreed]**.

## What we need from the utility

- A contact person for the network model and one for SCADA and communications.
- The network of one region: substations, feeders, switches, cables and lines with their data (Excel templates or CIM export).
- Read-only access to measurements and positions from the existing system for the trial, or an export of them.
- Servers for the region (two for continuous operation) and a network segment for commands.
- Protection settings of the trial region.
- Optionally: lists of metering points with the phase of each, and access to meter readings and contact centre data.

## Delivery and support

- Installation package for the utility's servers, with installation, update and removal commands.
- Documentation: architecture, installation guide, trial plan, user help.
- Training for administrators, dispatchers and instructors **[to be agreed]**.
- Updates and support with agreed response times **[to be agreed]**.

## Commercial terms

**[to be agreed]** We propose to agree the model after discovery, when the size of the network and the systems to connect are known. Possible structure:

| Item | Basis |
|---|---|
| Licence | Per region or by number of substations **[to be agreed]** |
| Implementation | Data import, trial, commissioning, per region **[to be agreed]** |
| Integration | Per connected system (SCADA, GIS, billing, meters) **[to be agreed]** |
| Support and updates | Annual **[to be agreed]** |

## Next step

A working meeting with the utility's operation and SCADA teams, a demonstration on a simulated network in the utility's language, and the list of data for the first region.
