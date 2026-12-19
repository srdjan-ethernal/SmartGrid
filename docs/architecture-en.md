# Ethernal Smart Grid system architecture

A proposal for a distribution utility with 37,237 substations. Draft for discussion, 14 Dec 2026, updated 17 Dec 2026 after phases one and two and the first parts of phases 3 to 22. The rest of the target architecture is not built yet. What exists today and what does not is described in the chapter "Current state and measured limits".

## Summary

**We divide the system into control regions, not into many small services.** Each region gets its own screens, calculation, interlocks and connection to the equipment. Outages, work orders, equipment, users and the network model stay shared.

- **Calculation speed is not an obstacle.** On a synthetic network of 37,237 substations one process ran a full cycle in 47 ms, and the cycle runs once per second.
- **Many simultaneous faults are no longer an obstacle.** The system used to run only one switching plan, so a new fault interrupted the previous one. After phase one it handles 100 faults in parallel on a network of that size, and a command still takes less than 1 s.
- **After phase two the regions run in parallel.** The centre and five regions of 7,556 substations each ran as separate processes on PostgreSQL. The failure of one region, of the centre or of the database did not stop the others.
- **The network model has been extended, but not checked on real data.** After the first part of phase three it has the 110 and 35 kV network with loops, 10 and 20 kV primary substations and bus couplers. How far the calculation deviates from measurements is not known until a real region is imported.
- **Uninterrupted operation is solved on one site.** After the first part of phase four a region can have two servers on the same database. When the active one was forcibly shut down, the standby took over in 16 s, and a command sent before the failure was not repeated.
- **The second site can take over with its own copy of the database.** In the trial a planned handover took 14 s, and a takeover after a sudden loss took 31 s. Everything was tested on one computer. Two separate servers and a real link between them still have to be checked.
- **Trial operation is ready, but waits for access to the existing system.** The server can run in monitoring only, so that it sends no command at all. It compares positions with an export from the existing system, measurements with positions, and counts the days without mismatches.
- **Gradual takeover of the equipment is ready.** Control is switched on only after a successful trial operation. Each switching device is tested with a crew on site before the system sends it commands on its own. Automatic FLISR waits for region acceptance.
- **Connections to billing, meters and the contact centre are ready for alignment.** Meters reveal low-voltage faults the system otherwise cannot see, and the contact centre exchanges customer calls and notifications without retyping. The data format waits for the utility's real systems.
- **The centre sees outages, work orders and equipment of all regions.** SAIDI and SAIFI for the whole utility are calculated from the copies the regions send after each change. The region does not depend on the centre for this, and the centre still has no path to the equipment.
- **Field crews manage their work orders from a phone.** They see only what is assigned to them, and the dispatcher sees their work immediately. The permit to work in a de-energized state is still issued only by the dispatcher.
- **A network change is approved by a second user.** Before that, both see exactly what changes compared with the network in operation. The previous network can be restored at once.
- **The plan after a fault can free up room on a fully loaded backup.** It transfers part of its load further on, and only then restores voltage. It works with the voltage the substations actually get from the 110 and 35 kV network.
- **A low-voltage outage is tied to a 0.4 kV feeder.** The metering point number from the bill finds the substation and the feeder by itself. A customer who is in two outages at the same time is counted once.
- **The server can be restored from a backup.** A database backup is made every night and restoring from it is tested at once. The administrator sees on one page what is still missing before real operation.
- **A dispatcher can practise on their own network, without risk.** The instructor sets faults and failures, and the system records the moves and compares them with what it would have done itself. Nothing from an exercise can reach the equipment.
- **Planned works have a programme before the crew sets out.** The system calculates the switching order, who is left without voltage and which time slot is better. The programme is approved by a second person, and commands still start only when the dispatcher approves them on the day of the works.
- **Plans also take solar plants into account.** A backup path that can carry the consumption does not have to carry the generation on a sunny day. The system checks this for every plan and says which plant to curtail and by how much.
- **Plans also check the protection.** After a transfer a feeder can be so long that the protection does not see a fault at its end. The system calculates fault currents and does not make such a plan, even when part of the customers wait longer because of it. Real protection settings are needed.
- **Plans use a load forecast from measurements.** For each feeder the system learns from the day type and the temperature, and checks its own error. Where the error is too large, the standard curves apply. The accuracy on real feeders is not known yet.
- **Overloads are seen hours in advance.** The system then proposes a transfer, and the dispatcher decides. Separately, it calculates where a different switching state would reduce losses. How much would be saved on the real network is not known yet.
- **The package for the first trial is ready.** The utility gets a list of the required data with templates, a program that checks the delivered data by itself, an installation for its own server and a trial plan. The next step is the data of one region.
- **Before further development we need to know what the utility already uses.** This decides whether we control the equipment ourselves or through their existing SCADA system.

![System divided into zones, the centre and regions](slike/sistem-en.svg)

*Red is the command path, blue is data, yellow is exchange with the business zone, green is signals from the field. Commands go only from the regions to the substations. The centre and the business zone cannot send them.*

## Current state and measured limits

Today's system is a single application (.NET 10, Blazor Server) with a SQLite or PostgreSQL database. Since phase two the same application runs as a region node or as the centre. The calculation runs in memory. Commands are executed one at a time, and plans are calculated in parallel with them. It does everything a smaller network needs: calculation, fault isolation and service restoration (FLISR), the IEC 104 link, outages, work orders and equipment.

The measurements were made on a synthetic network and on a laptop, with few repetitions. They show an order of magnitude, not a guarantee. The first table is the state before phase one:

| What was measured | 5,000 substations | 37,237 substations | Assessment at full size |
|---|---|---|---|
| Calculation cycle | 2.6 ms | 47 ms | Good |
| Command on a switching device | 3.7 ms | 53 ms | Good |
| One fault, with a proposed plan | 38 ms | 232 ms | Good |
| Entering 100 faults at once | not measured | 117 s | Bad, commands wait during that time. Solved in phase 1 |
| Putting the network into operation | 2.2 s | 13.5 s | Acceptable |
| Reading the network from Excel | 9.7 s | 8.4 s | Acceptable |
| Writing equipment from the model | 23 s (20,686 items) | 144 s (154,068 items) | Bad, must run in the background |
| Equipment list | 0.5 s | 2.9 s | Bad. Since phase 1 it is shown page by page, not measured again |
| Drawing of the whole network for the overview | 0.1 MB | 0.9 MB | Only the visible part should be sent |

The times for Excel and for writing equipment at the first size also include program start-up, so the two columns in those rows are not strictly comparable.

After phase one, on a network of 37,280 substations, with 100 faults and a dispatcher giving commands non-stop:

| What was measured | Simulation | Operation with equipment |
|---|---|---|
| Command, average | 35 ms | 55 ms |
| Command, slowest | 499 ms | 872 ms |
| Longest calculation cycle | 400 ms | 1.2 s |
| Most plans at the same time | 33 | 15 |
| All plans for remote-controlled devices completed | 23 s | 26 s |

These are the figures from the latest measurement. In earlier measurements with the same calculation the slowest command was between 504 and 701 ms. The simulation was sped up 10 times. In the second column the equipment was replaced by a reply after 0.4 s, without the IEC 104 protocol. The command time is the time in the core, without writing to the database, network and screens. With 100 trips at the same moment the margin up to 1 s is small, so splitting into regions still makes sense.

After phase two, on one computer: the centre and five regions of 7,556 substations each (37,780 in total), each process with its own database on the same PostgreSQL 18 server:

| Trial | Result |
|---|---|
| Starting all six processes | All regions reported to the centre, about 230 MB of memory per region, 165 MB for the centre |
| Shutting down one region | The other four keep working, sign-in works. After 16 s the centre shows it as unavailable, with its last known state |
| Shutting down the centre | Regions keep working and sign in users from the centre. After it comes back, the journals catch up to the last entry, with no duplicates |
| Shutting down PostgreSQL for 2 minutes | Processes keep running, pages open in 2 to 4 s, the dispatcher stays signed in, commands are refused. After it comes back, saving resumes by itself |
| A second server on the database of a running region | Refuses to start. The first region keeps working |
| Network import check | 0.4 s for 7,556 substations, 3.4 s for 37,745 substations |

The same automated tests (437) pass on SQLite and on PostgreSQL. Among them is a trial with the centre and five regions in one process, with a link interruption and 700 entries waiting.

After the first part of phase three, with the 110 and 35 kV network above medium voltage (one 110/35 kV substation per two primary substations, a 110 kV ring, a 35 kV network with loops):

| Network | Substations | 110 and 35 kV busbars | Import check | Cycle, average / longest | Command |
|---|---|---|---|---|---|
| One region | 7,556 | 96 | 0.3 s | 7 / 39 ms | 17–23 ms |
| Whole utility | 37,117 | 472 | 1.1 s | 25 / 121 ms | 45–58 ms |

The commands were opening a 35 kV line in a loop, opening and reclosing the HV side of a primary substation, and opening a feeder. The network is made up, so these figures say something about speed, not about accuracy. There are now 830 automated tests and they pass on SQLite and on PostgreSQL.

What in the code today prevents operation at this scale:

| Obstacle | Consequence | Solution |
|---|---|---|
| Network model checked only on a made-up network | It is not known how far the calculation deviates from measurements | Import of a real region and comparison with SCADA |
| One server per region | A computer failure means loss of monitoring of that region | A pair of servers per region |
| Outages, work orders and equipment in the region database | No overview and no indicators for the whole utility | Shared services in the centre |
| Sign-in with our own accounts | The utility manages users in two places | Sign-in through the utility's system |

Solved in phase two: commands of one region no longer wait for commands of another, the import accepts up to 40,000 substations, the database can be PostgreSQL, and rights are granted per region, with shift handover. The first part of phase three added the 110 and 35 kV network, several medium voltages and bus couplers. The first part of phase four added the standby server, a check of the right to control on every command, two-step sign-in, networks from which commands may be given, and the journal seal.

## Principles

1. **Human safety takes precedence over availability.** When the system is not sure of the state, it refuses the command.
2. **At any moment only one node may control a region.**
3. **A command is never repeated by itself**, not even after failover to the standby server.
4. **A region works even when it is cut off** from the centre, from other regions and from the business network.
5. **The business network never sends commands to the equipment.**
6. **As few parts as possible.** A new component is introduced only when a measurement shows it is needed.

## System components

### Region node

The heart of the system. It holds the network of one region in memory and is the only one that decides on switching operations in it.

- Network connectivity, power flow calculation, switching bans, alarms and FLISR. The interlocks are here too: rules that refuse a dangerous switching operation.
- Several plans at the same time. A plan locks the switching devices it uses and the feeders it affects. Another plan cannot touch them until the first one is finished.
- Runs as a pair: active and standby, on two sites.
- Grows out of today's `SmartGrid.Core` project, which already has no dependencies on screens or the database.

With five equal regions the average is about 7,450 substations per node. The real split will be uneven, but it has been measured that a node can handle the whole network.

### Connection to the equipment

It is moved out of the application into a separate process, so that restarting the screens does not break the connections. It supports two modes of operation:

| Mode | When | Who sends the command to the device |
|---|---|---|
| Through the existing SCADA system | At the start, where SCADA already runs | The existing system, at our request or only at the request of its dispatcher |
| Directly, IEC 60870-5-104 | Regions and substations without an existing system | Our region node |

**The proposal is to start through the existing system, and read only.** The same switching device must never have two masters. For each device the model records who controls it.

### Shared services

One application with separate modules, in two instances behind a load balancer:

- **Outages and customer calls (OMS):** records, SAIDI and SAIFI indicators for the whole utility.
- **Work orders and crews (WOM).** Switching bans and work permits are still confirmed by the region node.
- **Equipment and maintenance.** Long jobs run in the background, lists are read page by page.
- **Network model:** versions, checking and putting into operation per region.
- **Users:** sign-in through the utility's system (Active Directory or another OpenID Connect source), rights per region, shift handover.

### Screens

Blazor stays. The dispatcher screens run on the region servers, so that they work without the centre too, but as a separate process that talks to the node over gRPC. The centre has an overview of the whole network, without commands. The node sends only changes. The network drawing is kept in the browser, and details are loaded for the visible part.

### Database

PostgreSQL replaces SQLite, with a continuous copy on the second site. Each region has its own state database next to the node, and the shared services have their own central database. This way a region works even without a link to the centre.

| Data | Where it is | Retention |
|---|---|---|
| Positions, switching bans, plans | Region database | Permanent, with change history |
| Journal of commands and events | Region database, copy in the centre | Period set by the utility. An entry is never changed |
| Measurements | Region database, by month | Full resolution for a limited time, then averages |
| Outages, work orders, equipment | Central database | Permanent |
| Personal data from customer calls | Central database | Deleted after the agreed period expires |

Example of the measurement volume: if 10% of substations have remote monitoring with 20 signals each, that is about 74,500 signals. With one record every 15 minutes that is about 7.2 million rows per day. PostgreSQL handles this with the table partitioned by month. The percentage and the number of signals are assumptions; the real ones have to come from the utility.

### Exchange between the regions and the centre

The region node writes an event to its database together with the change, and a separate process then sends it to the centre until it gets a confirmation. After a link interruption the events arrive in order and none is lost. A separate messaging system is not needed to begin with.

This is how it was built in phase two. Every 2 s the region sends the centre a short status and new entries over HTTPS, with the region key. In its reply the centre returns up to which entry it has saved everything, and the user accounts of that region. The connection goes only from the region to the centre, so the centre has no path to the equipment. Deviation from this proposal: the dispatcher screens run in the same process as the node, without gRPC. Outages, work orders and equipment stay in the region database, and since phase eight the centre gets copies of them (see Whole-utility overview).

## Path of one command

![Path of one command from the dispatcher to the device and back](slike/komanda-en.svg)

*Writing before sending leaves a trace even when the server fails in the middle of a command.*

1. The dispatcher selects the switching device and confirms the switching operation.
2. The node checks the role, the region, the interlocks, the switching bans and whether a plan is already using the device.
3. The intent is written to the region database and to the backup site. Without that write the command is not sent.
4. The command goes to the equipment once: first select the device, then execute.
5. The position on the diagram changes only when the equipment reports it.
6. If the confirmation does not arrive, the outcome is "unknown". The dispatcher decides; the system does not repeat the command.

Steps 4, 5 and 6 already work like this today, and since phase one so does the write before sending in step 3. Since phase four that write also checks whether the node still has the right to control. Since phase seventeen the write also reaches the second site, but the command does not wait for it to get there. Whether it should wait is for the utility to decide (see Second site). The region check in step 2 still has to be done.

## Uninterrupted operation

The active node holds a time-limited right to control, which it keeps renewing in the region database. Each right comes with a number that only increases. The command write before sending checks that number in the same transaction, so a node that has lost the right cannot send a command even if it is not yet aware of it. The same applies to saving the state.

| Failure | What happens | Target |
|---|---|---|
| Active node fails | The standby takes the state from the database and reads the positions from the equipment again | Less than 60 s |
| Command in progress at the failure | The outcome is "unknown" until the equipment reports the position. The plan stops | No repetition |
| Screens fail | The dispatcher signs in on the other server of the region, the node keeps working | Less than 30 s |
| Link to the centre lost | The region keeps controlling. Work orders and equipment are shown by their last state | No interruption of control |
| Region database fails | New commands are refused until the copy takes over. Monitoring works | Less than 60 s |
| Loss of a whole site | The second site takes over, with the decision of the person on duty | Less than 15 min |
| Link to a substation lost | Positions become unreliable, commands are refused | Immediately |

The targets are a proposal. The failure of the active node was measured in the first part of phase four, on one computer: 16.0 s, of which 15 s is the validity period of the right to control. The loss of a site was measured in the first part of phase seventeen, also on one computer: 31 s. The other transitions have not been measured yet.

Two sites are not enough for automatic selection of the active node. A third vote is also needed, at least a small server at a third location. Without it the failover is approved by the person on duty. This is how it was done: the server on the second site waits for the person on duty on its side to enter a name and key, and the approval goes into the journal. Since phase seventeen there is also a third vote (see Second site).

## Network model

![Today's and the target network model](slike/mreza-en.svg)

*Circles are transformers, squares are switching devices on the feeder.*

The figure shows the model before phase three, when it knew one voltage and the primary substation as a source. The target model has:

- **Voltage levels** 110, 35, 20, 10 and 0.4 kV, and transformers as network elements.
- **Busbars with sections and bus couplers**, instead of one point per substation.
- **Meshed network calculation** for 110 and 35 kV. The existing calculation stays for the radial 20 and 10 kV feeders, because it is fast.
- **Link from the customer to the substation** and the 0.4 kV feeder through the metering point. The 0.4 kV network is not drawn, but it is known which substation and which feeder an outage affects. This was done in phase twelve.
- **Ownership:** each element belongs to exactly one region. A switching device on the boundary is managed by one region, and the other sees its position and loading. Reconnection across the boundary is approved by both dispatchers.

A model version goes through four states: imported, checked, approved, in operation. It is released per region. The rule that a switching ban must not disappear because of a file stays. How this works today is described in the chapter "Network changes".

Import from the geographic information system (GIS) or from another management system goes through the CIM format, if the utility exports it, or through agreed tables. Reading and writing CIM are done and described below, in "Exchange in CIM format". Excel stays for manual corrections and for adding what the export does not contain.

### Done in the first part of phase three

- **The 110 and 35 kV network** as a separate model: busbars, lines, transformers with on-load tap changers, bus couplers and points of supply from the transmission network. The calculation allows loops. It works with nodal voltages and sparse LU factorization of the matrix, which is rebuilt only when the switching state or a tap position changes.
- **Coupling with medium voltage** through primary substations. The consumption of a primary substation is a load on the 110 and 35 kV network, and the voltage of the HV busbar enters the feeder calculation. The two calculations are repeated until they agree, at most three times per cycle.
- **Several medium voltages:** each primary substation has its own voltage, 10 or 20 kV, and the substations take it over. Interlocks do not allow networks of different voltages to be connected.
- **Busbar sections and bus couplers** in primary substations. A section without supply from the 110 and 35 kV network gets voltage through the bus coupler, and interlocks refuse parallel operation of two transformers.
- **Import from Excel** with five new optional sheets, range and connection checks, and calculation during the check.
- **Supply network page** with commands, alarms, outages when a primary substation trips, and positions kept after a restart and after a new network version.

### Exchange in CIM format

CIM is an international standard for describing a power network. The system reads two of its applications: CGMES (IEC 61970-600), which transmission system operators use to exchange models, and CIM for distribution (IEC 61968-13). It writes CGMES 3.0.

- **Reading several files at once.** Equipment, state, connections and coordinates can be separate, zipped or not. The CIM version and the units of measure are recognized from the file and shown to the user.
- **From bay to section.** CIM describes every disconnector, circuit breaker and point between them, while this model has one switching device at each end of a section. The system finds the busbars, reduces the switching devices of one bay to one, and lists what it left out.
- **Nothing is assumed without a warning.** There is a warning when the normal state of a switching device is not recorded, when it is not known what is remote-controlled, when consumption is recorded at one moment instead of the peak, and when a disconnector or fuse would be proposed for interrupting load current.
- **Completing in Excel.** When something is missing from the export, for example the rated current, everything that was read is downloaded as Excel, completed and imported.
- **The same path to operation.** A network from CIM is also just a new version, which a second user approves before it is put into operation.
- **Export.** The network in operation and every version can be downloaded as CIM. The same element always has the same identifier, so another system can follow the changes. What CGMES does not have, such as the number of customers, the cable type and protection settings, goes into a separate file.

Checks on the networks that were available to us:

| Check | Result |
|---|---|
| Our network exported to CIM and imported again, six made-up networks | No difference, except the layout of the drawn diagram and the consumption type in junctions without customers |
| Eight public examples (CGMES 2.4.15, CGMES 3.0, CIM 17) | All read. Five contain a medium-voltage network with a primary substation and three do not, and the message says so |
| SimBench, 380 to 20 kV network | After opening the bus coupler between two transformers it was imported, with 8 feeders, 93 substations and junctions, and 108 busbars of 110 kV and above |
| CIGRE, 14 nodes at 20 kV, against the voltages given in the same example, with the same voltage at the primary substations and a circuit breaker added at the start of the feeder | Largest voltage difference 0.34%. Our feeder calculation does not include cable capacitance, and the example does |
| Made-up network of 37,117 substations, on a laptop | Export 24 s and 51 MB, import 27 s and about 940 MB of memory |

None of the five examples goes into operation without corrections. In two of them two transformers run in parallel, two have no switching devices because they were made for calculations, and one has no medium-voltage substations or sections. Something similar should be expected from the first real export.

The export is written according to the standard and checked with our own reader, but it has not been checked with an independent CGMES validator nor imported into another system.

Not supported yet: a transformer with three connected windings, a file that contains only differences, 0.4 kV feeders, switching states that differ by season, and keeping identifiers (mRID) from someone else's file.

### What remains in phase three

- Import of a real region and comparison of the calculation with measurements. This is the condition for completing the phase and requires the utility's data.
- Import of a real export from GIS or the existing system. CIM is supported and tested on public examples, but every system exports it slightly differently, so an export of one region is needed for alignment.
- Ownership and region boundaries, with a boundary switching device managed by one region.
- 110 and 35 kV switching devices in the SCADA signal list and on the diagram were added in phase twenty-one. A trial on real equipment remains.

## Security

The division follows IEC 62443: control zone, exchange zone and business zone.

- Connections are opened only from the control zone towards the exchange zone, never the other way round.
- The contact centre, the office and the field crews work through the exchange zone and cannot send a command.
- IEC 104 has no encryption and no authentication. The link to the substations goes through a closed network or a VPN, and IEC 62351 is added where the devices support it.
- Two-step sign-in for dispatchers (done). If the central sign-in does not work, the region has sealed backup accounts.
- The command journal is also sent to a separate server that the system administrator cannot change.
- Independent security testing before the first real command.

### Done in the first part of phase four

- **A pair of servers per region.** The right to control is a row in the region database with a 15 s validity period and a number that only increases. The standby server waits without loading and shows who is in control. When the right expires, it takes it over, loads the state and reads the positions from the equipment again. Sign-in keys are in the database, so the dispatcher stays signed in.
- **No double command.** The command write and the state save check the right in the same transaction. A test with the equipment simulator shuts down the server while a command is on its way: the equipment received exactly one command, and the new server marked it as unconfirmed.
- **Two sites.** The server on the second site does not take over on its own, only with the approval of the person on duty.
- **Two-step sign-in** with a code from a phone (TOTP) for dispatchers and administrators, with backup codes and a reset for a lost phone.
- **Networks for commands.** A command goes through only from a page opened from the listed networks. The screens can be viewed from elsewhere too.
- **Journal seal.** Each entry carries a code derived from the previous one, with a key that is not kept in the database. The database refuses changing and deleting entries, and the check shows the first entry that does not match.

### What remains in phase four

- A trial of the second site on separate servers. Copy monitoring, failover and the third vote were done in phase seventeen.
- Sending the journal to a separate server that the system administrator cannot change. Only then can deletion of the latest entries also be seen.
- Sealed backup accounts for when the central sign-in does not work.
- Dividing the network into zones, VPN to the substations and IEC 62351. These are network and equipment tasks, not application tasks.
- Backup connection to the equipment: the standby server opens the connection only when it takes over, so the device must accept a new connection while the old one may still be open. This needs to be checked with a real device.
- Independent security testing.

The obligations of a critical infrastructure operator under Serbian regulations should be confirmed with the utility's legal department. This document does not interpret them.

## Trial operation

Before the first real command one region runs alongside the existing system and only monitors the equipment. The condition for moving on to control is an agreed number of days without position mismatches.

### Done in the first part of phase five

Without access to the existing system, the part that does not depend on it was done. Everything was tested with the equipment simulator.

- **Monitoring only.** The server setting `Scada:ReadOnly` blocks commands in three places: control cannot be switched on, the session refuses the command, and the connection to the equipment does not send it even when it receives it directly. No page can turn it off.
- **Position comparison** with an export from the existing system, in Excel or CSV. Manual switching devices take their position from there. A device with a signal that does not match is a mismatch, unless the equipment reported a change after the export. A device that exists only in the existing system is a model error.
- **Measurements against positions.** Current or power where by the positions there is no voltage, and voltage that does not match the positions, are recorded when they are seen twice in a row.
- **Trial operation record.** The dispatcher explains every mismatch with a cause. An error of this system, of the model or of the signal list resets the count to zero, while an error of the existing system or of the equipment does not. Full days with at least one comparison are counted. The report for acceptance is in Excel.

### What remains in phase five

- Reading the state directly from the existing system, instead of an export to a file. The method depends on the system the utility uses (ICCP, OPC UA, database or export).
- Agreement with the utility on the number of days, the frequency of comparison and who explains the mismatches.
- The trial operation itself on one real region, with a real network model and signal list.

## Control and roll-out

The first real commands are given in one region, after a successful trial operation. Then the equipment is taken over device by device, and the regions one by one. The condition for completion is the utility's acceptance of each region.

### Done in the first part of phase six

Done and tested with the equipment simulator. The rules apply to real equipment, and for training they can also be switched on in a trial.

- **Control after trial operation.** The server does not allow control of real equipment until the latest trial operation has ended with its condition met.
- **Commissioning point by point.** Each switching device with a command is tested in both directions, while a crew on site watches whether it moves. Before sending, it is shown how many customers will be left without voltage. Until commissioning the device is operated by crews, in FLISR plans too. The test is valid until the wiring in the signal list changes.
- **Region acceptance.** It is recorded when all switching devices have been commissioned. Only after that can FLISR run automatically. The record with all tests is in Excel.
- **Overview in the centre.** For each region it shows whether it is in trial operation, how many switching devices have been commissioned and whether it has been accepted.
- **Withdrawal.** A switching device goes back to testing, and the acceptance is cancelled. Everything that depends on it stops at once: control, automatic FLISR and plans.

### What remains in phase six

- The first real command and testing with a real device and crew, after the independent security testing from phase four.
- Acceptance of the first region, then of the others in turn. Each goes through trial operation, commissioning and acceptance.
- Agreement with the utility on who tests, who signs the record and when testing is repeated.

## Connections to other systems

| System | What we exchange | Direction | Priority |
|---|---|---|---|
| Existing SCADA | Positions, measurements, later commands | Both | First |
| GIS | Network model and coordinates | To us | First |
| Billing and metering points | Customer, metering point, substation | To us | First |
| Smart meters | Loss and return of voltage, loading | To us | Second |
| Contact centre | Customer calls and outage notifications | Both | Second |
| Business system and warehouse | Work orders, material, fixed assets | Both | Third |
| Transmission system operator | State at the 110 kV boundary | Both | Third |

Each connection is a separate add-on. If it fails, the system keeps working with the latest data and shows this clearly.

### Done in the first part of phase seven

The connections with priority "First" and "Second" that do not depend on what the real system looks like were done. They have been tested only with automated tests.

- **A key for each system.** The administrator registers a system and gets a key that is valid only for its type of data. Only a hash of the key is stored.
- **Metering points from billing.** A list with the metering point number and the substation, without personal data, arrives by a call or from Excel. The Connections page compares the number of metering points with the number of customers in the network model.
- **Smart meters.** Loss and return of voltage per metering point. Three meters without voltage in a substation that has voltage point to a low-voltage fault. Several substations of the same feeder point to a switching device whose position should be checked. Meters still without voltage after the end of an outage are shown on the outage.
- **Contact centre.** It records customer calls by metering point and gets a reply for the customer. It asks about the supply of a metering point, outages in progress and announcements of planned works. An announcement with a programme is sent only when the outage has been approved.
- **Connection status.** For each system it shows when it last reported and its last error. A system that is silent longer than agreed is flagged, and this one keeps working with the latest data.

### What remains in phase seven

- Aligning the data format with the utility's real billing, meter and contact centre systems. Possibly also a converter for their format.
- The network model from GIS, which waits for a real export (phase 3).
- The business system and warehouse, and the transmission system operator (priority "Third").
- The retention period for meter events and personal data from customer calls should be set with the utility. Since phase thirteen the system deletes according to the period the administrator enters.
- The connections go through the exchange zone. The network between zones is configured outside the application.

## Whole-utility overview

The utility's management looks at reliability indicators for the whole company, not per region. That is why the centre must have the outages, work orders and equipment state of all regions. The source stays the region: it works even when the centre does not respond, and the centre keeps only copies for overviews and reports.

### Done in the first part of phase eight

This phase was not in the original plan. Transfer to the centre was left over from phase two, and it was done now because the shared services (OMS and WOM for the whole utility) need it.

- **Copies of outages and work orders.** With its regular report the region sends the outages and work orders that have changed, at most 200 at a time. It remembers what the centre has confirmed, so it does not send the same thing twice. Once a day it resends everything from the last 400 days, in case the centre has lost something. After a link interruption the changes arrive by themselves.
- **No personal data or descriptions.** An outage is sent with the substations and the number of customers, without notes and customer calls. A work order is sent with its name, crew and deadlines, without the description of the work.
- **Reliability for the whole utility.** The Outages page in the centre gives SAIDI, SAIFI, CAIDI, MAIFI and energy not supplied per region and in total, for the selected period, and an Excel report. Each region is calculated with its own number of customers and its own time. Only what belongs to the mode the region is now running in is shown, and the centre warns when regions run in different modes.
- **Open work orders of all regions** with the number of overdue, urgent and unassigned ones, per region.
- **Equipment per region.** The region overview shows how much equipment is in service, how much is in poor condition or at high risk, and how many periodic jobs are overdue.
- **Rights.** A user with the "Regions only" right sees only the outages and work orders of their own regions. Links from the lists lead to the region screens.

### What remains in phase eight

- The full equipment list in the centre, with search by type and manufacturer for procurement. At present the centre has only totals.
- Crews of all regions in one place, and help to a neighbouring region in a big storm.
- Reports for the regulator in the form it requires, once the utility provides it.
- The retention period for copies in the centre.

## Field crews

Until phase nine everything from the field was entered by the dispatcher, over the phone. Now the crew does it itself, and the dispatcher decides on the work permit.

### Done in the first part of phase nine

- **A separate role.** A user with the Crew role is tied to one crew. They see only its work orders. The network diagram, lists and reports are closed to them, as is everything added in the future, until it is explicitly allowed.
- **The work order on the phone.** The crew reports that it has set out and that it is on site, confirms steps, enters material, hours, notes and the fault cause, and sends photos. It sees the numbers of the customers who reported the fault only while the work order is open.
- **The work permit stays with the dispatcher.** The crew requests it, and the dispatcher issues it only when the work site is isolated, de-energized and under a switching ban. The crew cannot move a switching device or remove a switching ban.
- **Work site status on the screen.** The phone checks it every 10 s. If the work site is no longer safe, the screen tells the crew to leave it at once. When there is no connection for 25 s, the screen says the state is unknown and that the dispatcher should be called.
- **Poor connection.** Entered text stays on the phone until the server confirms the write. The same action sent twice is written once. Nothing is sent later on its own, because a safety confirmation could arrive when it is no longer valid.
- **The fault cause** the crew finds goes into the outage only if the dispatcher has not already entered it.

### What remains in phase nine

- Access from the mobile network through the exchange zone, with HTTPS from phase thirteen. At present it has been checked only on the same computer.
- Trials on real phones and with a real crew.
- A notification on a locked phone. At present the warning works only while the page is open, so it does not replace a call from the dispatcher.
- Working fully without a connection, for example in a basement substation.
- The crew's position on the map, and the material warehouse.

## Network changes

A wrong file changes the picture the dispatcher works from: what is supplied from where, which switching device is remote-controlled and how much a line may be loaded. Until phase ten an imported network was valid as soon as the administrator confirmed it.

### Done in the first part of phase ten

- **Four steps.** The administrator imports a version, reviews the differences and writes why the network is changing. A dispatcher or another administrator approves it. Only then is it put into operation. Whoever imported or submitted the version cannot approve it.
- **Comparison by element.** It lists what is new, removed and changed, with the old and new value. Changes that matter for operation come first: connections, normal state, remote control and loading limits. Next to them are the totals, the highest loading and the lowest voltage of both networks, and all changes can be downloaded in Excel.
- **Records that lose their element.** Equipment, unfinished work orders and metering points whose element does not exist in the new version are listed before approval.
- **An approval applies to an exact difference.** The imported content does not change any more. If a different network is put into operation in the meantime, the version must go through approval again.
- **Restoring the previous network** does not wait for approval. Switching bans and positions are carried over then too, and the restore is refused if a switching ban would disappear.
- **Trace.** Who imported, submitted, returned, approved and released the version, when and why, stays with the version and in the journal.

### What remains in phase ten

- A trial on real changes of one region, and agreement with the utility on who approves which type of change.
- Showing the new version on the diagram before it is put into operation.
- Approving part of the changes. At present a version is approved or returned as a whole.
- An overview of the versions of all regions in the centre, and approval by both regions when a boundary switching device changes.

## Restoration after a fault

Until phase eleven a plan could make at most one load transfer per part of the network, and it worked with the nominal voltage of the 110 and 35 kV network. When the backups were almost full, the first meant that some substations waited for the repair for no reason. The second meant that a plan could count on voltage that was not there.

### Done in the first part of phase eleven

- **Up to three transfers in a row.** If the backup feeder is full, the planner first transfers part of its load to a neighbouring one. If that one is full too, it relieves that one first. Everything is done with remote-controlled switching devices.
- **Nobody loses voltage permanently because of others.** Substations that are transferred are without voltage briefly, and the plan states how many customers that is.
- **Real voltage and the 110 and 35 kV network.** The plan works with the voltage the primary substation gets and with the real tap changer position. It refuses a transfer that would overload a line or transformer above it.
- **A part left behind an already supplied substation** is no longer forgotten. The earlier plan did not make a new proposal for it.
- **Return to the normal state does not overload the backup.** With increased loading, the earlier order briefly pushed up to 147% through one feeder. The crew is on site before every opening after which something has to be closed manually.

On a small network, for all 33 possible faults and six loading levels from 100 to 160%, the automatic plan was compared with all possible positions of the remote-controlled switching devices. Every time it left the same number of customers without voltage as the best possible one. That comparison does not count solutions that would permanently take voltage away from someone who has it.

How much is gained depends on how full the backups are. Total customers without voltage after all switching operations, for the same list of faults:

| Network | Loading | Earlier planner | Current planner |
|---|---|---|---|
| 33 faults, small network | normal | 601 | 601 |
| 33 faults, small network | 20% higher | 1,132 | 994 |
| 13 faults, 1,200 substations | normal | 1,443 | 1,443 |
| 13 faults, 1,200 substations | 20% higher | 8,455 | 7,030 |

At 30% higher loading on the network of 1,200 substations the new planner leaves slightly more customers without voltage: 23,411 instead of 22,721. The difference comes from the fact that it now respects the real voltage above the primary substations. When that part of the network is left out, both planners give the same number.

On a network of 37,000 substations, with 100 faults entered within a few seconds, all plans were ready in 12 s, and at 20% higher loading in 35 s. Approving a plan took at most 0.26 s. A single plan on the network of 1,200 substations with almost full backups is calculated in up to 0.9 s, which is slower than before (0.5 s), but it is calculated in parallel with the commands.

### What remains in phase eleven

- A trial on a real network, where it can be seen how full the backups really are.
- A load relief proposal also when there is no fault, for example when the loading rises while a repair is in progress.
- Switching operations in the 110 and 35 kV network as part of the plan.

## Low voltage and customers

A low-voltage fault cannot be seen from the medium-voltage network, so it is learned about from customer calls and meters. Until phase twelve such an outage belonged to the whole substation, and the dispatcher selected it manually. A customer was counted twice if the whole substation also lost voltage during that time.

### Done in the first part of phase twelve

- **0.4 kV feeders in the network model.** They come with the network import, with a name and a fuse. When a new version is approved they are shown like the other changes.
- **A metering point knows its feeder.** The data comes from billing and is optional. The Connections page shows how many metering points have it, and when a list is received, feeders that do not exist in the network are listed.
- **A customer call finds the location by itself.** The dispatcher or the contact centre enters the metering point number from the bill, and the system finds the substation, the feeder and the outage in progress. A customer on another feeder of the same substation does not get a wrong answer.
- **An outage for one feeder.** When three customer calls or three meters without voltage come together, the system proposes the feeder and the number of customers. The substation data shows the state of each feeder.
- **Each customer is counted once.** If a customer is affected at the same time by a low-voltage fault and by an outage of the whole substation, they belong to the outage that started first. The region, the Excel report and the centre all count the same way.

The counting was checked on 300 randomly generated examples, by comparing it with tracking each customer separately. On a made-up network of 1,257 substations with about 300,000 metering points, replacing the whole list takes about 13 s on a PostgreSQL database, and the meter overview by substation about 0.25 s.

### What remains in phase twelve

- A trial with a real list of metering points. The benefit depends on how accurate the substation and feeder data is.
- Lines, the diagram and measurements in the 0.4 kV network. For that reason there is no calculation and no energy not supplied for low-voltage outages.
- Reconnection between 0.4 kV feeders. Until the system tracks it, a customer stays recorded on their normal feeder.

## Preparation for real operation

Until phase thirteen the database had no backup, network access was not protected, and data about people was kept with no time limit. With that, the system cannot go to the utility even for a trial.

### Done in the first part of phase thirteen

- **A backup that is really tested.** It is made once a day, while the system is running. From each backup a test database is made at once and compared with what was recorded, and only then is the backup counted as good.
- **A backup before a new version.** The program makes it before it changes the database. If the backup fails, the database stays as it is.
- **Restore without deletion.** The existing database is never overwritten. After a restore, control of the equipment is switched off, and everyone sees that switching bans and permits need to be checked.
- **Retention periods.** The administrator enters them for personal data from customer calls, meter events and photos from the field. Before deletion they see the number of records. The journal is not deleted.
- **HTTPS as a requirement.** Unprotected pages redirect to the protected address, and other systems are refused. The server tracks the certificate expiry and picks up a new one without interrupting operation. The same applies to the standby server.
- **One page on the server status.** Backup, disk space, certificate, two-step sign-in, journal key, networks for commands and retention periods. What is urgent is shown in the navigation.

On a 1.1 GB PostgreSQL database, with three million made-up meter events and 2,000 photos, the backup together with the restore test took about 1 min 50 s and took up about 680 MB. It was measured twice, on a laptop. While the test runs, the database server needs room for one more database of that size.

### What remains in phase thirteen

- A continuous copy of the database on the utility's servers. Until there is one, with a backup once a day, up to one day of work can be lost.
- A restore on another server, with the people who will do it at the utility.
- A certificate issued by the utility, and its renewal.
- Encryption of the backups. Until then they are protected only by access to the folder.
- Retention periods according to regulations, confirmed by the data protection officer. Text that the dispatcher types into a work order is not deleted by the retention period.

## Dispatcher training

Big faults are rare, so a dispatcher meets the hardest situations only when they happen. An exercise gives them these in advance, on the network they actually control.

### Done in the first part of phase fourteen

- **A separate copy of the network for each exercise.** It uses the same calculations, interlocks and plans as real operation. It has no connection to the equipment and writes nothing to the real journal, outages or customer calls.
- **Events set by the instructor.** A fault, a switching device that does not execute commands, loss of the link to a substation, higher loading and customer calls. They can be added in the middle of the exercise too.
- **Exercise proposals from the network itself.** The system finds faults after which there is something to decide, and makes up to five exercises from them. For the whole network of 37,353 nodes this took 1.4 s.
- **A score that can be checked.** The same exercise is also calculated without people, and the trainee is compared with that. Each part of the score states how it was obtained. Someone who leaves early does not do better than someone who finished the job.
- **The instructor gives the verdict.** The system calculates the points, and a person decides whether the exercise is passed and writes a comment.
- **A dispatcher on shift does not practise.** While they are monitoring real equipment, an exercise cannot start.

On the same large network one step of an exercise sped up 60 times took 10 ms on average, and calculating the score took 4 to 6 s, in the background. It was measured on a laptop, with one exercise.

### What remains in phase fourteen

- Score weights and limits, aligned with the utility's instructors. The current ones are our proposal.
- A separate instructor role. At present this is the region administrator.
- An exercise from a real event, based on the journal record.
- A joint exercise for several people, for example a dispatcher and a crew.
- Work orders, low voltage and equipment in the exercise.

## Planned works

Until phase fifteen the system showed for a work order only which switching devices isolate the work site. The dispatcher worked out the switching order alone, and customers were notified before anyone had checked whether the outage could be carried out.

### Done in the first part of phase fifteen

- **An outage programme for each work order.** The parts of the network behind the work site are first transferred to a backup path, and only then is the work site isolated. The order is checked with the same interlocks and limits as any other switching operation, for the loading from the start to the end of the works.
- **An exact list of customers.** The programme separates those who are without voltage until the end of the works from those who have only a short interruption. In the example network, switching off substation Z13 leaves its 120 customers without voltage, and the remaining 840 behind it have an interruption shorter than a minute.
- **Comparison of time slots.** For the selected day every start time from 5 to 22 h is calculated. Other approved works at the same time are also taken into account.
- **A second person approves.** On approval the programme is calculated again. If it has changed in the meantime, it goes back for rework.
- **Customer notification.** The system warns when the deadline is near and no notification has been recorded. The contact centre gets the announcement only when the programme has been approved, with a separate list of short interruptions.
- **Execution on the day of the works.** The steps are calculated from the network state at that moment and wait for approval on the diagram. Switching bans are set automatically after the last step. When the dispatcher removes them, the system proposes the return.
- **Extending the works.** Before a new end time is recorded, it is checked whether the network can hold until then. If it cannot, the dispatcher must confirm it explicitly.

On a synthetic network of about 1,200 substations, 50 random work sites, substations and sections, were checked. For each programme obtained it was checked that all steps can be carried out, that the work site is isolated and that the customer list is correct. On a synthetic network of 39,004 nodes only the time was measured: a programme was obtained for all 50 sites, and the longest calculation took 180 ms on a laptop.

### What remains in phase fifteen

- The deadline for notifying customers according to the utility's rules. The current 48 hours is our proposal, and the administrator can change it.
- Several work orders in one outage, so that the same substation is not switched off twice.
- Switching off a whole primary substation, and works in the 110 and 35 kV network.
- Works in the low-voltage network.
- Planned works of all regions in the centre.
- Actually sending notifications to customers. At present the system provides the list, and the contact centre sends it.

## Solar plants

Until phase sixteen plans were calculated as if there were no solar generation. That is the stricter case when consumption is high. When consumption is low and the plant is large, energy flows in the opposite direction and can overload a line or raise the voltage exactly on a path that otherwise has enough room.

### Done in the first part of phase sixteen

- **Plants are part of the network model.** They are imported from Excel with the substation, the installed and the approved power. Small rooftop systems stay as a total per substation, because the system does not track them individually.
- **A second check of every plan.** Besides peak consumption, a sunny day with low consumption is also checked. If the network cannot take all the generation, the plan states which plants to curtail and to what percentage. In the example network, works at substation Z13 would lead to 178% loading in June, and with both plants at 55% it is 98%.
- **Agreement with the plant.** In operation with equipment the system does not send a command to the plant. It tells the dispatcher what needs to be agreed, and the dispatcher records what was agreed. After the return to the normal state it reports that the curtailment is no longer needed. In the simulation it does this by itself.
- **Crew safety.** For work in a substation with a plant, the permit cannot be issued until the plant is recorded as disconnected. If a measurement shows it is still producing power, the permit is refused and the system raises a critical alarm.
- **Outlook for the next 4 hours and 24 hours.** Clear sky and the expected consumption are calculated, with a curtailment proposal if limits are exceeded.
- **Check of a new plant.** For the selected substation and power, the voltage, the voltage change and the loading for a summer day are calculated, as well as the highest power that still fits within the limits.
- **Curtailment record.** For each curtailment the reason, the user, the duration and an estimate of the energy not fed in are kept, with export to Excel.

Everything has been checked only on a made-up network and with the equipment simulator. That consumption on a sunny day is as low as 70% of normal, and that a plant comes back only 5 minutes after an outage, are our assumptions, not the utility's data.

### What remains in phase sixteen

- The utility's list of plants, with approved powers and the conditions from the connection agreements.
- Voltage limits and the permitted voltage change according to the utility's rules. The offered 105% and 2% are our starting proposal.
- A cloud cover forecast. Without it the system assumes clear sky, so generation on a cloudy day is overestimated.
- Commands to the plant and reactive power control, if the agreements allow them.
- The plant's contribution to fault current, its protection and harmonics when checking a new plant. Until then the check does not replace a connection study.
- Generation and curtailments of all regions in the centre.

## Second site

Since phase four a region has a standby server, but both run on the same database. If the building with the database is lost, everything since the last nightly backup is lost. The second site therefore also has its own database, which continuously follows the main one. This creates a new danger: the two databases cannot lock each other, so after a link interruption both sites could control the same network. Most of the work in this phase is the rules that prevent this.

### Done in the first part of phase seventeen

- **Copy monitoring.** The "Maintenance" page shows whether the copy is reporting, how far behind it is, whether a server is waiting on the second site and whether the third vote is working.
- **Planned handover.** The administrator hands over control with one button. The last entry is an offer to the second site, so a copy that sees it surely also has everything before it.
- **Takeover after the loss of a site.** With a third vote it happens automatically, after 20 s of silence. Without one it is approved by the person on duty, with name and key, after 75 s. A copy that was more than 60 s behind never takes over without a person.
- **The third vote** is a small database at a third location, which knows only which site is in control. One can serve all regions.
- **A cut-off site stops sending commands.** If it sees neither the copy nor the third vote, after 15 s it refuses commands, and monitoring continues. The other site needs more time to take over than this one needs to stop. This holds only when the third vote is configured.
- **An old database does not go back into operation.** A server on a site that has come back sees that the other database is newer and stays aside until its database is rebuilt as a copy. If it does not see the other site, it does not continue on its own, but asks the person on duty.
- **Check before commands.** After a sudden failover, control is switched off until switching bans and work permits have been checked, because the last entries may not have arrived.

Trial with two PostgreSQL servers, two processes and a third vote on one computer, with a 15 s validity period for the right to control:

| Failover | Until the page is open | Data |
|---|---|---|
| Planned handover | 14 s | All entries transferred |
| Forcibly shut down server and database | 31 s | Last data in the copy about 2 s old |

The trial also revealed two bugs, which have been fixed. A site where only the database had failed kept renewing the third vote, so the other site would never take over. A page open in the browser used up the whole time allowed for server shutdown, so the last save and the handover of control were being cancelled. The second bug had existed before.

In this trial the changes reached the copy as files through a folder, not over a continuous network connection. Promoting the copy to the main database is the same, but the speed and the behaviour on a link interruption are not.

### What remains in phase seventeen

- Two separate servers with a continuous connection between the databases, and the third vote at a real third location. Also test a link interruption, not only a shutdown.
- A decision on whether a command waits for confirmation of the write on the second site too. Then nothing is lost even on a sudden interruption, but without the second site commands stop.
- Connection to the equipment from the second site: the devices must accept connections from its address too.
- The address for users. At present they open the address of the second site. A single name that is switched over is set up by the utility.
- The same trial for the centre. It uses the same code, but it has not been run for it.
- A failover exercise with the people on duty, at least once a year. The frequency is our proposal.

## Protection and fault currents

Until phase eighteen a plan checked loading and voltage, but not protection. When a neighbour takes over a feeder, a fault at the new end is much farther from the primary substation and its current is lower. If it drops below the setting, the circuit breaker does not trip and the faulted line stays energized. This is dangerous for people and for equipment, and on the diagram everything looks correct.

### Done in the first part of phase eighteen

- **Fault currents at every point.** The maximum and minimum are calculated, using the method of IEC 60909, both for the present and for the normal state. The 110 and 35 kV network is included, with its loops and with what is currently switched off in it.
- **Settings are part of the network model.** They are imported from Excel per circuit breaker. A settings change goes through the same approval as any other network change and is listed among the important changes in the comparison.
- **Five checks for each circuit breaker.** Whether it sees the weakest fault, whether it would trip because of load, whether it can interrupt the highest current, whether it waits for the circuit breaker upstream of it, and whether the line withstands the heating.
- **Plans respect the protection.** The plan after a fault and the planned works programme do not create a supply arrangement in which the protection would not work. When someone stays without voltage because of this, the plan says why.
- **The dispatcher decides on manual closing.** They see a warning before the command, the journal records that they closed despite it, and an alarm stays while such a state lasts. Return to the normal state is never refused because of protection.
- **Backup paths in advance.** For each open switching device between two feeders it shows whether the protection would be adequate if the neighbour took over the whole feeder.

In the example network with long overhead lines, the weakest fault on feeder B1 after such a takeover gives 177 A, while the neighbour's protection is set to 180 A. Without the check the plan would restore voltage to all customers behind the fault. With the check, 124 customers in the two substations closest to the fault wait for the repair. With a setting of 140 A all would get voltage. The system shows this, but does not change the setting.

On a made-up network of 7,604 substations the overview of all circuit breakers takes about 0.03 s, and checking 1,424 backup paths about 2 s.

In the tests we compared the fault currents only with hand calculations on small networks. A sensitivity of 1.5 and at least 1.2 in a plan, a margin of 1.2 between load and setting, 0.3 s between two circuit breakers, and a line heated to 90 °C are our assumptions, not the utility's rules.

### What remains in phase eighteen

- Real protection settings, breaking capacity and short-circuit power on the high-voltage side. Without the last one the system calculates higher currents than the real ones, and that is the less safe side.
- Comparison with the program the utility now uses to set protection, on a few real feeders.
- Limits according to the utility's rules instead of ours.
- Earth faults. They depend on how the neutral point is earthed and are calculated differently.
- Curves where the time depends on the current, transformer protection and auto-reclosing.
- The contribution of solar plants to fault current.
- A second settings group on the device, which would be switched on before a transfer. Then a longer feeder could also be supplied safely.

## Load forecast

Until phase nineteen the system calculated consumption from three standard curves, for households, commercial customers and industry. They are the same every day of the year. In operation with equipment they were corrected by the current measurement, but that does not help for works scheduled for next week, for a Sunday instead of a working day, or for a sudden cold spell.

### Done in the first part of phase nineteen

- **Hourly consumption of each feeder.** The system records it while the whole feeder is energized and being measured. The record follows the feeder by its code, so it stays when the network is changed.
- **A forecast anyone can check.** It takes the average day of the same type, corrected for temperature, with more recent days weighing more. Holidays are counted according to the law, including Easter.
- **Backtesting.** Each of the last 28 days is forecast only from the days before it. The error is shown on the screen, next to the error of the simplest forecast, "same day last week".
- **Plans use it only when it is good.** At least three weeks of measurements and an error of up to 25% are needed. The plan then also adds as much as consumption previously exceeded the forecast. For other feeders the existing calculation applies, and the plan states what was used.
- **Works are calculated for their own day.** For works on a Sunday, Sunday consumption is used, and for works lasting several days, the heaviest of them.
- **Temperature and earlier measurements.** The average daily temperature is entered on the screen or imported from Excel. Earlier measurements can be imported the same way, so the forecast does not have to wait three weeks.

Everything has been tested only on measurements we made up ourselves, by the same rules the forecast works by. This proves that the calculation is correct, not that it is accurate on a real network. On a laptop, training the forecast for 600 feeders from 120 days takes about 3 s. On a made-up network of 7,604 substations the consumption for a 4-hour plan is obtained in about 0.04 s, and for two-week works in about 1.6 s.

The limits of 16 and 22 °C, 120 days, three day types and an allowed error of 25% are our assumptions.

### What remains in phase nineteen

- Hourly measurements for a few real feeders, for at least one winter and one summer, and the real temperature. Only then can the error be stated.
- Temperature from the meteorological service, instead of manual entry. For a large region, several measurement locations instead of one.
- Cloud cover, for feeders with many solar plants. At present the system adds clear-sky generation to the measurement.
- Consumption per substation from smart meters. At present the feeder forecast is split among substations by the standard curves.
- Special days that only the utility knows: bridge holidays, school holidays and the operation of large customers.
- A forecast for the whole utility in the centre.

## Loading and losses

Until phase twenty, for an overload without a fault, the system only raised an alarm, and only once it occurred. It took the switching state as given and could not say whether another one would be better.

### Done in the first part of phase twenty

- **A warning hours in advance.** Every 15 minutes the expected consumption for the next 4 hours is calculated. The warning says which line, transformer or voltage will cross the limit, and in about how many hours.
- **Load relief proposal.** The planner that makes room on backup feeders after a fault now does so without a fault too. It looks for the fewest transfers and the fewest customers with a short interruption. It uses a manual switching device only if remote-controlled ones are not enough.
- **The dispatcher decides.** Load relief never starts on its own, not even when FLISR is automatic, because it interrupts customers who have voltage. A rejected proposal is not repeated for 4 hours.
- **Return when there is room.** It is proposed only when the loading after it would not exceed 90% in the next 24 hours, so that the same customers are not transferred every day.
- **Switching state with lower losses.** The calculation moves normally open switching devices, one at a time, as long as there are savings. Each change must preserve loading, voltage, protection, room for solar plants and supply after a fault at the start of both feeders.
- **The proposal goes through approval.** The changes are downloaded as a new network version, which a second person approves. The system does not change the normal state by itself.

The calculation was checked on the example network by comparing it with all possible switching states. In four trials with random consumption its losses were no more than 2% above the lowest possible. On a made-up network of 7,556 substations, on a laptop, the regular loading check takes 0.2 to 0.5 s. Proposals for nine overloads at once took 17 s to calculate; in operation this runs in the background. The loss calculation with ten changes takes about 10 s.

In a trial in the browser the system announced at 4 in the morning a transformer overload at about 8 o'clock. After the approved transfer no transformer was above 96% at 8:30, and 591 customers had only a short interruption.

On our made-up networks the saving is small, about 0.1% of losses when remote-controlled switching devices are not replaced with manual ones. This says nothing about how much would be saved on the real network.

The limits of 80%, 90% and 95%, the 4-hour horizon and the minimum saving of 50 kWh per week are our assumptions.

### What remains in phase twenty

- A real network and real consumption per feeder. Only then can it be seen how accurate the warnings are and how large the saving is.
- Loading and losses in the 35 and 110 kV network and in transformers. The model has no data on transformer losses.
- The effect of solar generation on losses.
- Partial load relief, when full relief is not possible, and demand reduction by agreement with large customers.
- Different switching states for winter and summer. At present it is calculated for the next seven days.
- The cost of a transfer: crew time and wear of switching devices against the value of the saving. This is for the utility to decide.

## Control of the 110 and 35 kV network

Until phase twenty-one the 110 and 35 kV switching devices were controlled only in simulation. With real equipment the dispatcher would neither see nor operate them, and primary substations would always be calculated as supplied.

### Done in the first part of phase twenty-one

- **One signal list for both networks.** Position, command, protection, voltage, current and power are entered the same way as for medium voltage. The proposed list for the active network includes these switching devices too, and lists without them keep working.
- **The same rules for commands.** A command is executed only when the equipment reports the position. Switching bans, testing of switching devices before commissioning, comparison with the existing system, and operation through the station staff when there is no command, all apply too.
- **Supply is not lost because of one signal.** A primary substation is without supply only when both the positions and the measured voltage show it. If they disagree, an alarm comes after 10 seconds, and the customers are not treated as being without voltage.
- **A command that affects a whole primary substation waits alone.** Until it is confirmed, no other command can start in the region. This way two correct commands cannot together cause parallel operation or an unnecessary outage.
- **Circuit breaker trip.** The system records it, opens an outage and warns before reclosing, also at the other end of the same line.
- **The 110 and 35 kV diagram** is drawn automatically from the model, with the same switching devices, labels and commands as the medium-voltage diagram.

In a trial in the browser, with the equipment simulator, a fault on a 35 kV line opened the circuit breakers at both ends, and no customer was left without voltage because the other side of the ring took over the supply. When the second line was then also opened by command, the system announced before sending that 2,803 customers would be without voltage, and that is how many there were. When the line was closed, voltage returned to everyone.

On a made-up network of 37,353 substations, with 472 busbars of 110 and 35 kV, the system processed one change in at most 0.3 s, and a command on a primary substation switching device started in 0.12 s. The network of a large region is long on the diagram, so it is viewed part by part, with panning and search.

The 10-second limit and the threshold of half the nominal voltage are our assumptions.

### What remains in phase twenty-one

- A trial with the real equipment of one primary substation. We wrote both the simulator and the system, so they agree even where a device would not.
- Transformer voltage regulation: tap changer position and command. Until then the position is only an estimate.
- Bay rules: disconnectors, earthing switches and the switching order. This requires single-line diagrams of the primary substations.
- Proposed switching operations in the 110 and 35 kV network after a trip, and fault location.
- Work orders, work permits and equipment records for the 110 and 35 kV network.
- The boundary of responsibility with the transmission system operator. It determines which 110 kV switching devices the utility may operate at all.

## Package for the first trial

The completion of most earlier phases waits for the same thing: the data and the server of one real region. Until phase twenty-two the utility had no list of what it needs to prepare, nor a way to check it itself, and the installation required development tools.

### Done in the first part of phase twenty-two

- **List of required data.** For each type of data it states when it is needed, what it enables and where it is usually kept, and for the network also what does not work if the data is missing. The list comes with blank templates and the same templates filled in for a made-up network.
- **Check before import.** All files are read together: the network from Excel or in CIM format, signals, switching device states, metering points, consumption measurements and equipment. It looks for errors in each, mismatches between them, and data that looks like a placeholder for unknown values.
- **Data quality report.** For ten capabilities of the system it states whether they can be tested, partly or not, why, and what is missing. The report is in Word, and all findings are in Excel.
- **Check at the utility.** The same check runs on an ordinary computer, without installation, database or internet. The data can therefore be corrected before anyone sends it.
- **Installation on a Windows server.** The package contains everything needed, including .NET. Before start-up the settings, certificate, port, folders and backups are checked, and each item that is not right states what needs to be done.
- **Start in monitoring only.** The settings created by the installation block commands to the equipment and require HTTPS.
- **New version and rollback.** Settings and data are kept, and the previous program is saved. When the application is stopped it first saves its state, and a second instance cannot start on the same data.
- **First trial plan.** Roles, steps, conditions for moving to the next step, measurement of success, risks and the record.

Installation, start-up, forced termination, a new version and removal were tested on one Windows 11 computer, in a test folder and without administrator rights. The Task Scheduler task that starts the application with the computer was checked by Windows but not registered, so start-up with the real account and folder permissions has not been tested yet.

The step durations, success conditions and warning limits in the data check are our assumptions. The utility confirms or changes them before the start.

### What remains in phase twenty-two

- Installation on a real Windows server, with administrator rights, the task and the utility's certificate.
- Checking and correcting the data of the first real region. Only then will it be seen whether the templates are understandable and whether the check looks for the right things.
- An installation for Linux, if the utility requires it. The PostgreSQL database, the standby server and the second site are not part of the trial package.
- Code signing of the program, so that Windows and the utility's IT department can verify who it comes from.

## Initial hardware

Estimate for five regions and two sites, deliberately with a margin. In the measurement the whole network took up about 380 MB of memory.

| Purpose | Count | Per server |
|---|---|---|
| Region node, screens and connection to the equipment | 10 (5 pairs) | 8 cores, 32 GB |
| Region database | 10 (5 pairs) | 4 cores, 16 GB, fast disk |
| Shared services and whole-network overview | 2 (1 per site) | 8 cores, 32 GB |
| Central database | 2 | 8 cores, 64 GB, fast disk |
| Exchange zone | 2 | 4 cores, 16 GB |
| Third vote | 1 | 2 cores, 4 GB |
| Test environment and training | 3 | 8 cores, 32 GB |

All of them can be virtual, as long as the pairs are not on the same physical machine.

## Build order

Each phase delivers a working system. The next one starts only when the previous one meets its condition.

| Phase | What is done | Completion condition | Scope |
|---|---|---|---|
| 1. Core (completed 15 Dec 2026) | Several plans at the same time, plan calculation without stopping commands, write before the command, lists page by page | 100 faults on 37,237 substations, with a command still shorter than 1 s | Medium |
| 2. Database and regions (completed 15 Dec 2026) | PostgreSQL, regions, rights per region, shift handover | Five regions run in parallel. The failure of one does not affect the others | Large |
| 3. Network model (in progress: the part that does not need real data is done) | Several voltages, transformers, sections, loop calculation, exchange in CIM format, import from GIS | A real region imported, and the calculation comparable with measurements | Large |
| 4. Redundancy and security (in progress: condition met in a trial on one computer) | Node pairs, two sites, zones, two-step sign-in | Shutting down a server in the middle of a command does not cause a double command | Large |
| 5. Trial operation (in progress: the part that does not need the existing system is done) | One region, read only alongside the existing system | The agreed time without position mismatches | Medium |
| 6. Control and roll-out (in progress: the part that does not need equipment is done) | Real commands, then region by region | Acceptance by the utility per region | Large |
| 7. Connections to other systems (in progress: the part that does not need real systems is done) | Billing and metering points, smart meters, contact centre, then the business system and the transmission system operator | Customer calls and notifications go through the contact centre without retyping, and meters reveal low-voltage faults in a real region | Medium |
| 8. Whole-utility overview (in progress: transfer of outages and work orders and equipment totals done) | Outages, work orders and equipment of all regions in the centre, reliability indicators for the whole utility | Indicators from the centre equal to the sum of the region reports on real data | Medium |
| 9. Field crews (in progress: the part that does not need the mobile network is done) | Work orders on the phone, work permit request, material, cause and photos from the field | The crew of one region manages its work orders without retyping by the dispatcher | Medium |
| 10. Network changes (in progress: the part that does not need real data is done) | Version check and approval, comparison with the network in operation, restore of the previous one | A real change of one region has gone through approval at the utility | Small |
| 11. Better restoration after a fault (in progress: the part that does not need real data is done) | Several load transfers in one plan, real voltage of the 110 and 35 kV network, return without overload | Plans for faults in a real region are no worse than the decisions of its dispatchers | Medium |
| 12. Low voltage and customers (in progress: the part that does not need real data is done) | 0.4 kV feeders, metering point tied to a feeder, outage for one feeder, counting without duplicates | Customer calls of one real region find the correct substation and feeder by themselves | Medium |
| 13. Preparation for real operation (in progress: the part that does not need the utility's servers is done) | Backup with restore test, data retention periods, HTTPS, server status page | The database of one region restored from a backup on a utility server, and the retention periods confirmed by the utility | Medium |
| 14. Dispatcher training (in progress: the part that does not need the utility is done) | Exercises on a copy of the network, events set by the instructor, score compared with the system's own run | Dispatchers of one region have done exercises, and the instructor has confirmed that the score matches theirs | Medium |
| 15. Planned works (in progress: the part that does not need real data is done) | Outage programme, comparison of time slots, approval, notice to customers, execution and return | Programmes for real works of one region carried out without unannounced changes | Medium |
| 16. Solar plants (in progress: the part that does not need real data is done) | Plants in the model, plan check for a sunny day, curtailments, check of a new plant | Calculated voltage and loading on a feeder with a real plant comparable with measurements | Medium |
| 17. Second site (in progress: tested on one computer) | Continuous database copy, planned handover, takeover after loss of a site, third vote | Failover carried out between two utility servers, with a link interruption and loss of a server | Medium |
| 18. Protection and fault currents (in progress: the part that does not need real data is done) | Fault current calculation, settings check, plans that respect protection, backup paths | Currents and findings for real feeders agree with the protection department's calculation | Medium |
| 19. Load forecast (in progress: the part that does not need real data is done) | Hourly feeder consumption, forecast by day type and temperature, error check, plans that use it | On real feeders the error is lower than that of the "same day last week" forecast | Medium |
| 20. Loading and losses (in progress: the part that does not need real data is done) | Warning before overload, load relief and return proposal, switching state with lower losses | On a real feeder the announced overload matches the measurement, and the saving after the change has been measured | Medium |
| 21. Control of the 110 and 35 kV network (in progress: the part that does not need real equipment is done) | 110 and 35 kV switching devices and measurements in the signal list, commands, trips, diagram | One real primary substation operated from the system, without mismatches with the existing one | Medium |
| 22. Package for the first trial (in progress: the part that does not need the utility's data and server is done) | List of data with templates, data check and report, installation, trial plan | The data of one region has passed the check, and the system runs on a utility server | Medium |

Phases 1 and 2 are completed. Of phase 3, everything that is possible without real data has been done: the 110 and 35 kV network, several medium voltages, sections and bus couplers, and exchange in CIM format. Real data is needed to complete it. Of phase 4 the first part has been done: the server pair, the rights check on commands, two sites with approval by the person on duty, two-step sign-in, networks for commands and the journal seal. The phase condition was met in a trial on one computer: a server shut down in the middle of a command did not cause a double command. Of phase 5, monitoring only, position comparison with an export from the existing system, the check of measurements against positions and the trial operation record with a report have been done. The trial operation itself requires access to the existing system and a real region. Of phase 6, gradual takeover of the equipment has been done: control only after a successful trial operation, commissioning device by device with a crew on site, region acceptance before automatic FLISR, and the overview in the centre. The first real commands require equipment and acceptance by the utility. Phase 7 was added after the first six. Connections to billing, smart meters and the contact centre have been done, with the status of each connection. Alignment with the real systems requires their data. Phase 8 was added after the seventh. The centre now gets the outages and work orders of all regions and the equipment totals, and calculates reliability indicators for the whole utility. Phase 9 was added after the eighth. The crew on the phone manages its work orders and requests a work permit, and the dispatcher sees this at once. Access from the mobile network and a trial with a real crew remain. Phase 10 was added after the ninth. A new network version goes into operation only when it is approved by a second user, who sees all differences. A trial on real changes remains. Phase 11 was added after the tenth. The plan after a fault can transfer load several times and works with the real voltage of the 110 and 35 kV network. A trial on a real network remains. Phase 12 was added after the eleventh. A customer call by metering point number finds the substation and the 0.4 kV feeder, and a customer in two simultaneous outages is counted once. A trial with a real list of metering points remains. Phase 13 was added after the twelfth. The database gets a backup from which restoring is tested at once, data about people gets a retention period, and access gets protection over HTTPS. A trial on the utility's servers remains. Phase 14 was added after the thirteenth. A dispatcher practises on a copy of their network, and the system compares them with what it would have done itself. A trial with real dispatchers and alignment of the score remain. Phase 15 was added after the fourteenth. A planned outage has a programme, a time slot and a customer list, approved by a second person. A trial on real works remains. Phase 16 was added after the fifteenth. Every plan is also checked for a sunny day, and plant curtailments are tracked from the proposal to the record. Comparison with measurements on a feeder with a real plant remains. Phase 17 was added after the sixteenth. The second site has its own copy of the database and takes over under rules that prevent both from controlling at the same time. A trial on two separate servers remains. Phase 18 was added after the seventeenth. A plan no longer creates a supply arrangement in which the protection would not see a fault. Real settings and comparison with the protection department's calculation remain. Phase 19 was added after the eighteenth. Plans and works use a forecast from measurements instead of the same curve every day. A check on real measurements remains. Phase 20 was added after the nineteenth. The system announces overloads and proposes load relief, and the switching state with lower losses goes through approval of a new network version. A check on a real network remains. Phase 21 was added after the twentieth. The 110 and 35 kV switching devices are operated through the same connection to the equipment and have their own diagram. A trial on a real primary substation remains. Phase 22 was added after the twenty-first. The utility gets everything it needs for the trial to start: the data list, the check, the installation and the plan. Its data and server remain.

## Key decisions

| Decision | Why | Rejected | When we change it |
|---|---|---|---|
| Split by regions | A fault, storm or maintenance stays within one region | One node for the whole country, even though it would cope in terms of speed | If the utility controls from one centre |
| Shared services in one application | Fewer parts to maintain and monitor | A separate service for each module | If a module needs its own release cycle |
| In-memory calculation | Measured 47 ms for the whole network | Calculation in the database | No reason |
| PostgreSQL | Reliable replication, no licence, same EF Core | SQL Server, SQLite | If the utility prescribes another database |
| Events through the database | They are not lost and there is no new system | Kafka, RabbitMQ | If the number of consumers grows |
| Start with read only | No risk to existing operations | Replacing the SCADA system all at once | After a successful trial operation |

## What we need to learn from the utility

These questions change the architecture, so they come before phase 2:

1. Which SCADA, DMS, OMS and GIS systems do they already use or are they procuring, and from whom? Public announcements mention both an [extension of the existing SCADA system](https://biznis.rs/vesti/srbija/eds-automatizuje-srednjenaponsku-distributivnu-mrezu-u-zemlji/) and [cooperation with Schneider Electric](https://blog.se.com/energy-management-energy-efficiency/2025/12/23/modernizing-serbias-grid-how-eds-is-building-a-resilient-renewable-future-with-schneider-electric/). We could not open the second article; we know only its title.
2. How many regions and dispatch centres are there, and who may control what?
3. How are the 37,237 substations divided by voltage and region? How many of them have remote monitoring?
4. Can the GIS or the existing system export a connected network, and in what format? If it is CIM: which version and profile, does it contain switching devices per bay, the normal state, rated currents and the number of customers?
5. Do the metering points have the substation and the 0.4 kV feeder recorded, and how accurate is that data?
6. Which regulations, retention periods and availability requirements apply?
7. Who manages the protection settings, in what form are they kept, and by what rules are they determined?
8. Are there hourly feeder measurements, for what period, and where is the temperature taken from?
9. By what rules is the switching state chosen today, and does it differ between winter and summer?

The data of one region, without personal data, is enough to start. What exactly needs to be prepared is described in the list of required data from the package for the first trial, and how the trial runs in the document "First trial plan".

## Risks

| Risk | How we reduce it |
|---|---|
| The utility already has or is procuring a similar system | Question 1 first of all. A possible role is outages, work orders and equipment alongside the existing system |
| The network data is incomplete or outdated | Checks on import, one region, comparison with the state in the field |
| Two systems control the same switching device | One master per device, start with read only |
| The protocol has been tested only with our simulator | An independent tool and a real device before trial operation |
| The measurements are from a synthetic network | Repeat them on a real region and on server hardware |
| The team is small for a system that runs around the clock | On-call duty and support are contracted before phase 5 |
