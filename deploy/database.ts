import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";

export type ManagedDatabase = {
    connectionString: pulumi.Output<string>;
    vpcConfig: {
        subnetIds: pulumi.Output<string>[];
        securityGroupIds: pulumi.Output<string>[];
    };
};

export function addManagedPostgres(applicationName: string, target: "aws" | "floci", databaseName: string,
    username: string, password: pulumi.Input<string>, provider: aws.Provider): ManagedDatabase {
    const tags = { application: applicationName, managedBy: "omny-core-aspire", target };
    const logicalName = (suffix: string) => `${applicationName}-${suffix}`;
    const physicalName = (suffix: string) => {
        const tail = `-${suffix}`;
        return `${applicationName.slice(0, 63 - tail.length)}${tail}`;
    };

    const vpc = new aws.ec2.Vpc(logicalName("network"), {
        cidrBlock: "10.42.0.0/16",
        enableDnsSupport: true,
        enableDnsHostnames: true,
        tags: { ...tags, Name: physicalName("network") }
    }, { provider });
    const zones = aws.getAvailabilityZonesOutput({ state: "available" }, { provider });
    const zone = (index: number) => zones.names.apply(names => {
        if (names.length < 2) throw new Error("A managed PostgreSQL deployment requires two available availability zones.");
        return names[index];
    });
    const privateSubnets = [
        new aws.ec2.Subnet(logicalName("database-private-a"), {
            vpcId: vpc.id, cidrBlock: "10.42.1.0/24", availabilityZone: zone(0), mapPublicIpOnLaunch: false,
            tags: { ...tags, Name: physicalName("private-a") }
        }, { provider }),
        new aws.ec2.Subnet(logicalName("database-private-b"), {
            vpcId: vpc.id, cidrBlock: "10.42.2.0/24", availabilityZone: zone(1), mapPublicIpOnLaunch: false,
            tags: { ...tags, Name: physicalName("private-b") }
        }, { provider })
    ];
    const lambdaSecurityGroup = new aws.ec2.SecurityGroup(logicalName("application-security"), {
        vpcId: vpc.id,
        description: `${applicationName} backend egress`,
        egress: [{ protocol: "-1", fromPort: 0, toPort: 0, cidrBlocks: ["0.0.0.0/0"] }],
        tags: { ...tags, Name: physicalName("application-security") }
    }, { provider });
    const databaseSecurityGroup = new aws.ec2.SecurityGroup(logicalName("database-security"), {
        vpcId: vpc.id,
        description: `${applicationName} PostgreSQL ingress from application backends`,
        ingress: [{ protocol: "tcp", fromPort: 5432, toPort: 5432, securityGroups: [lambdaSecurityGroup.id] }],
        egress: [{ protocol: "-1", fromPort: 0, toPort: 0, cidrBlocks: ["0.0.0.0/0"] }],
        tags: { ...tags, Name: physicalName("database-security") }
    }, { provider });

    if (target === "aws") {
        const gateway = new aws.ec2.InternetGateway(logicalName("internet-gateway"), {
            vpcId: vpc.id, tags: { ...tags, Name: physicalName("internet-gateway") }
        }, { provider });
        const publicSubnets = [
            new aws.ec2.Subnet(logicalName("egress-public-a"), {
                vpcId: vpc.id, cidrBlock: "10.42.101.0/24", availabilityZone: zone(0), mapPublicIpOnLaunch: true,
                tags: { ...tags, Name: physicalName("public-a") }
            }, { provider }),
            new aws.ec2.Subnet(logicalName("egress-public-b"), {
                vpcId: vpc.id, cidrBlock: "10.42.102.0/24", availabilityZone: zone(1), mapPublicIpOnLaunch: true,
                tags: { ...tags, Name: physicalName("public-b") }
            }, { provider })
        ];
        const publicRouteTable = new aws.ec2.RouteTable(logicalName("egress-public-routes"), {
            vpcId: vpc.id,
            routes: [{ cidrBlock: "0.0.0.0/0", gatewayId: gateway.id }],
            tags: { ...tags, Name: physicalName("public-routes") }
        }, { provider });
        for (const [index, subnet] of publicSubnets.entries())
            new aws.ec2.RouteTableAssociation(logicalName(`egress-public-association-${index}`), {
                routeTableId: publicRouteTable.id, subnetId: subnet.id
            }, { provider });

        const egressIp = new aws.ec2.Eip(logicalName("egress-ip"), {
            domain: "vpc", tags: { ...tags, Name: physicalName("egress-ip") }
        }, { provider });
        const nat = new aws.ec2.NatGateway(logicalName("egress-nat"), {
            allocationId: egressIp.id, subnetId: publicSubnets[0].id,
            tags: { ...tags, Name: physicalName("egress-nat") }
        }, { provider, dependsOn: [gateway] });
        const privateRouteTable = new aws.ec2.RouteTable(logicalName("database-private-routes"), {
            vpcId: vpc.id,
            routes: [{ cidrBlock: "0.0.0.0/0", natGatewayId: nat.id }],
            tags: { ...tags, Name: physicalName("private-routes") }
        }, { provider });
        for (const [index, subnet] of privateSubnets.entries())
            new aws.ec2.RouteTableAssociation(logicalName(`database-private-association-${index}`), {
                routeTableId: privateRouteTable.id, subnetId: subnet.id
            }, { provider });
    }

    const subnetGroup = new aws.rds.SubnetGroup(logicalName("database-subnets"), {
        subnetIds: privateSubnets.map(subnet => subnet.id),
        tags: { ...tags, Name: physicalName("database-subnets") }
    }, { provider });
    const database = new aws.rds.Instance(logicalName("database"), {
        identifier: physicalName("database"),
        engine: "postgres",
        instanceClass: "db.t4g.micro",
        allocatedStorage: 20,
        maxAllocatedStorage: 20,
        storageType: "gp3",
        dbName: databaseName,
        username,
        password,
        port: 5432,
        dbSubnetGroupName: subnetGroup.name,
        vpcSecurityGroupIds: [databaseSecurityGroup.id],
        publiclyAccessible: false,
        storageEncrypted: true,
        multiAz: false,
        backupRetentionPeriod: target === "aws" ? 7 : 0,
        // Emulated databases are disposable. On AWS, turn protection off in a separate change before deleting the stack.
        ...(target === "aws"
            ? { skipFinalSnapshot: false, finalSnapshotIdentifier: physicalName("database-final"), deletionProtection: true }
            : { skipFinalSnapshot: true, deletionProtection: false }),
        applyImmediately: true,
        tags: { ...tags, Name: physicalName("database") }
    }, { provider });
    const ssl = target === "aws" ? "Require" : "Disable";
    return {
        connectionString: pulumi.secret(pulumi.interpolate`Host=${database.address};Port=${database.port};Database=${databaseName};Username=${username};Password=${password};SSL Mode=${ssl}`),
        vpcConfig: { subnetIds: privateSubnets.map(subnet => subnet.id), securityGroupIds: [lambdaSecurityGroup.id] }
    };
}
